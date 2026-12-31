#if COOP_DEBUG_TOOLS
using Blasphemous.ModdingAPI;
using Framework.Managers;
using Gameplay.GameControllers.Entities;
using HarmonyLib;
using System;
using System.Collections.Generic;
using Tools.Level.Interactables;

namespace Blasphemous.Multiplayer.Client.Players;

// Observe the native sequence. The execution object outlives the enemy in some
// reset paths, so keep the original IDs even when Unity reports a null target.
[HarmonyPatch]
internal static class EnemyExecutionDiagnostics
{
    private static int? _interactionId, _targetId;

    [HarmonyPostfix, HarmonyPatch(typeof(Execution), "OnStart")]
    private static void Ready(Execution __instance) => Record(__instance, "ready");

    [HarmonyPostfix, HarmonyPatch(typeof(Tools.UI.InputIcon), "Fade")]
    private static void Prompt(Tools.UI.InputIcon __instance, float __0)
    {
        if (__0 > 0f && _interactionId.HasValue)
        {
            var interaction = __instance.GetComponentInParent<Execution>();
            if (interaction != null)
                Record(interaction, "prompt");
        }
    }

    [HarmonyPostfix, HarmonyPatch(typeof(Tools.Level.Interactable), "OnEventLaunched")]
    private static void Animation(Tools.Level.Interactable __instance, string __0)
    {
        if (__instance is Execution execution && __0 == "INTERACTION_START")
            Record(execution, "animation-start");
    }

    [HarmonyPostfix, HarmonyPatch(typeof(Execution), "ShowPlayer")]
    private static void Visibility(Execution __instance, bool __0) =>
        Record(__instance, __0 ? "shown" : "hidden");

    [HarmonyPostfix, HarmonyPatch(typeof(Execution), "InteractionEnd")]
    private static void End(Execution __instance) => Record(__instance, "end");

    [HarmonyPrefix, HarmonyPatch(typeof(Execution), "AddProgressToAC27")]
    private static void BeforeProgress(Execution __instance) => Record(__instance, "beforeAC27");

    [HarmonyPostfix, HarmonyPatch(typeof(Execution), "OnDispose")]
    private static void Disposed(Execution __instance) => Record(__instance, "disposed");

    internal static void Removing(Enemy enemy, string reason)
    {
        if (_targetId.HasValue && enemy != null && enemy.GetInstanceID() == _targetId)
            ModLog.Warn($"[CoopExecution] stage={reason} interaction={_interactionId} target={_targetId} frame={UnityEngine.Time.frameCount}");
    }

    internal static void Record(Execution interaction, string stage)
    {
        try
        {
            if (stage == "hidden" || stage == "accepted" || stage == "rejected" || stage == "knockdown" || stage == "confirmed")
            {
                if (Main.Multiplayer?.NetworkManager?.IsConnected != true ||
                    (interaction.Penitent != null && interaction.Penitent != Core.Logic?.Penitent))
                    return;
                _interactionId = interaction.GetInstanceID();
                _targetId = interaction.ExecutedEntity != null ? interaction.ExecutedEntity.GetInstanceID() : (int?)null;
            }
            if (!_interactionId.HasValue || interaction.GetInstanceID() != _interactionId)
                return;

            var enemy = interaction.ExecutedEntity;
            var player = interaction.Penitent;
            var locks = Core.Input == null ? null :
                AccessTools.Field(typeof(InputManager), "inputBlockers")?.GetValue(Core.Input) as List<string>;
            string role = enemy == null ? "missing" : EnemySync.IsMirroredEnemy(enemy) ? "replica" :
                EnemySync.IsAuthoritativeEnemy(enemy) ? "executor" : "untracked";
            ModLog.Info($"[CoopExecution] stage={stage} interaction={_interactionId} target={_targetId} " +
                $"name={interaction.name} room={Core.LevelManager?.currentLevel?.LevelName} frame={UnityEngine.Time.frameCount} " +
                $"role={role} inRange={interaction.PlayerInRange} consumed={interaction.Consumed} using={interaction.BeingUsed} " +
                $"executing={player != null && player.IsOnExecution} visible={player != null && player.SpriteRenderer != null && player.SpriteRenderer.enabled} " +
                $"locks=[{(locks == null ? "unknown" : string.Join(",", locks.ToArray()))}]");
            if (stage == "disposed")
                _interactionId = _targetId = null;
        }
        catch (Exception error)
        {
            ModLog.Warn($"[CoopExecution] Could not log {stage}: {error.Message}");
        }
    }
}
#endif
