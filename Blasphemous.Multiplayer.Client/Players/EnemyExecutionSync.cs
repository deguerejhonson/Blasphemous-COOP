using Blasphemous.ModdingAPI;
using Framework.Managers;
using Framework.Util;
using Gameplay.GameControllers.Combat;
using Gameplay.GameControllers.Entities;
using HarmonyLib;
using System;
using System.Collections.Generic;
using Tools.Level.Interactables;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.Players;

[HarmonyPatch]
internal static class EnemyExecutionSync
{
    internal const string Marker = "!ko";

    private sealed class Prompt
    {
        internal Execution Interaction;
        internal bool Confirmed, Started;
    }

    private static readonly Dictionary<Enemy, Prompt> Prompts = new();
    private static Execution _active;
    internal static GameObject SpawningPrefab { get; private set; }

    // OnUse owns this target from ShowPlayer(false) to the native Destroy call.
    // A checkpoint may detach it from a spawner but must not invalidate that reference.
    internal static bool OwnsTarget(Enemy enemy) => _active != null && _active.ExecutedEntity == enemy;

    [HarmonyPrefix, HarmonyPatch(typeof(EntityExecution), nameof(EntityExecution.InstantiateExecution))]
    private static void BeforeSpawn(EntityExecution __instance, out GameObject __state)
    {
        __state = SpawningPrefab;
        SpawningPrefab = __instance.ExecutionPrefab;
    }

    [HarmonyFinalizer, HarmonyPatch(typeof(EntityExecution), nameof(EntityExecution.InstantiateExecution))]
    private static void AfterSpawn(GameObject __state) => SpawningPrefab = __state;

    private static readonly System.Reflection.MethodInfo BindEvents =
        AccessTools.DeclaredMethod(typeof(Tools.Level.Interactable), "CheckAnimationEvents");

    internal static bool HasPrompt(Enemy enemy) =>
        Prompts.TryGetValue(enemy, out var prompt) && prompt.Interaction != null &&
        !prompt.Started && !prompt.Interaction.Consumed && prompt.Interaction.gameObject.activeInHierarchy;

    // The game creates this object outside the enemy hierarchy. Keep the actual
    // interaction, not a second copy of the sprites in the skills or VFX stream.
    [HarmonyPostfix, HarmonyPatch(typeof(EntityExecution), nameof(EntityExecution.InstantiateExecution))]
    private static void Created(GameObject ___execution)
    {
        if (___execution == null || Main.Multiplayer?.NetworkManager?.IsConnected != true)
            return;

        var interaction = ___execution.GetComponentInChildren<Execution>();
        var enemy = interaction != null ? interaction.ExecutedEntity : null;
        if (enemy == null || !EnemySync.TryGetEnemyKey(enemy, out _))
            return;
        if (Prompts.TryGetValue(enemy, out var old) && old.Interaction != interaction)
        {
            if (old.Started)
            {
                Discard(interaction);
                return;
            }
            RetirePrompt(enemy);
        }
        Prompts[enemy] = new Prompt { Interaction = interaction, Confirmed = EnemySync.IsAuthoritativeEnemy(enemy) };
#if COOP_DEBUG_TOOLS
        EnemyExecutionDiagnostics.Record(interaction, "knockdown");
#endif
    }

    internal static void ReceivePrompt(Enemy enemy, Vector3 position)
    {
        if (EnemySync.IsEncounterEnemyDefeated(enemy))
            return;
        if (!Prompts.TryGetValue(enemy, out var prompt) || prompt.Interaction == null)
        {
            var trait = enemy.GetComponentInChildren<EntityExecution>(true);
            if (trait == null || trait.ExecutionPrefab == null)
                return;
            // Use the accepted snapshot, not the previous interpolated frame.
            enemy.transform.position = position;
            trait.InstantiateExecution();
            if (!Prompts.TryGetValue(enemy, out prompt) || prompt.Interaction == null)
                return;
        }
        if (prompt.Confirmed || prompt.Started)
            return;
        prompt.Interaction.transform.position = position;
        prompt.Confirmed = true;
        if (enemy.SpriteRenderer != null)
            enemy.SpriteRenderer.enabled = false;
#if COOP_DEBUG_TOOLS
        EnemyExecutionDiagnostics.Record(prompt.Interaction, "confirmed");
#endif
    }

    internal static void ClearConfirmedPrompt(Enemy enemy)
    {
        if (Prompts.TryGetValue(enemy, out var prompt) && prompt.Confirmed)
            RetirePrompt(enemy);
    }

    internal static void RetirePrompt(Enemy enemy)
    {
        if (Prompts.TryGetValue(enemy, out var prompt) && !prompt.Started)
        {
            Prompts.Remove(enemy);
            Discard(prompt.Interaction);
        }
    }

    private static void Discard(Execution interaction)
    {
        if (interaction == null)
            return;
        interaction.gameObject.SetActive(false);
        UnityEngine.Object.Destroy(interaction.gameObject);
    }

    internal static void Clear()
    {
        foreach (var prompt in Prompts.Values)
            if (!prompt.Started)
                Discard(prompt.Interaction);
        Prompts.Clear();
    }

    [HarmonyPrefix, HarmonyPatch(typeof(Execution), "OnDispose")]
    private static void Disposed(Execution __instance)
    {
        if (ReferenceEquals(_active, __instance))
            _active = null;
        var enemy = __instance.ExecutedEntity;
        if (!ReferenceEquals(enemy, null) && Prompts.TryGetValue(enemy, out var prompt) &&
            prompt.Interaction == __instance)
            Prompts.Remove(enemy);
    }

    internal static bool CanTriggerUse(Animator animator)
    {
        if (!animator.isActiveAndEnabled || animator.runtimeAnimatorController == null)
            return false;
        foreach (var parameter in animator.parameters)
            if (parameter.name == "USED" && parameter.type == AnimatorControllerParameterType.Trigger)
                return true;
        return false;
    }

    // This is the last native predicate after E, range, grounded and attack cooldown,
    // before IsOnExecution, input blockers or ShowPlayer(false). Never synthesize input.
    [HarmonyPostfix, HarmonyPatch(typeof(Execution), "get_PlayerIsOnSameFloor")]
    private static void BeforeUse(Execution __instance, ref bool __result, Animator ___interactorAnimator,
        Animator ___interactableAnimator, CollisionSensor[] ___sensors)
    {
        if (!__result || Main.Multiplayer?.NetworkManager?.IsConnected != true)
            return;
        var enemy = __instance.ExecutedEntity;
        if (enemy == null)
        {
            __result = false;
            return;
        }
        if (!Prompts.TryGetValue(enemy, out var prompt))
            return;
        __result = false;
        var animator = ___interactorAnimator;
        if (prompt.Interaction != __instance || prompt.Started || !prompt.Confirmed ||
            !EnemySync.IsRoomSyncActive || !EnemySync.TryGetEnemyKey(enemy, out var key) ||
            EnemySync.FindRoomEnemy(key) != enemy || EnemySync.IsEncounterEnemyDefeated(key) ||
            enemy.Dead || !enemy.gameObject.activeInHierarchy || __instance.Locked ||
            __instance.Penitent == null || __instance.Penitent != Core.Logic?.Penitent ||
            __instance.Penitent.IsOnExecution || ___sensors == null || ___sensors.Length < 2 ||
            ___sensors[0] == null || ___sensors[1] == null || ___interactableAnimator == null ||
            animator == null || !animator.gameObject.activeInHierarchy || animator.runtimeAnimatorController == null ||
            animator.GetComponent<AnimatorEvent>() == null || BindEvents == null)
        {
#if COOP_DEBUG_TOOLS
            EnemyExecutionDiagnostics.Record(__instance, "rejected");
#endif
            return;
        }

        // Reuse the native subscription. CheckAnimationEvents detaches its previous listener first.
        try
        {
            animator.enabled = true;
            animator.fireEvents = true;
            animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            if (CanTriggerUse(animator))
            {
                BindEvents.Invoke(__instance, null);
                __result = true;
            }
        }
        catch (Exception error)
        {
            ModLog.Warn($"[CoopExecution] Could not prepare {__instance.name}: {error.Message}");
        }
#if COOP_DEBUG_TOOLS
        EnemyExecutionDiagnostics.Record(__instance, __result ? "accepted" : "rejected");
#endif
    }

    [HarmonyPrefix, HarmonyPatch(typeof(Execution), "ShowPlayer")]
    private static void Starting(Execution __instance, bool __0)
    {
        var enemy = __instance.ExecutedEntity;
        if (!__0 && enemy != null && Prompts.TryGetValue(enemy, out var prompt) &&
            prompt.Interaction == __instance)
        {
            prompt.Started = true;
            _active = __instance;
        }
    }
}
