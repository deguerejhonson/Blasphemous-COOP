using Blasphemous.ModdingAPI;
using Framework.Managers;
using Gameplay.GameControllers.Enemies.Menina.Attack;
using HarmonyLib;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client
{
    [HarmonyPatch(typeof(MeninaGroundWave))]
    internal static class GuardainfanteWaveDiagnostics
    {
        private static object currentLevel;
        private static int loggedWaves;

        [HarmonyPostfix]
        [HarmonyPatch(nameof(MeninaGroundWave.TriggerWave))]
        private static void LogTrigger(MeninaGroundWave __instance)
        {
            if (CanLog())
                Log("trigger", __instance);
        }

        [HarmonyPrefix]
        [HarmonyPatch(nameof(MeninaGroundWave.Attack), new System.Type[0])]
        private static void LogDamageFrame(MeninaGroundWave __instance)
        {
            if (CanLog())
                Log("damage-frame", __instance);
        }

        private static bool CanLog()
        {
            var level = Core.LevelManager?.currentLevel;
            if (level == null)
                return false;
            if (!ReferenceEquals(currentLevel, level))
            {
                currentLevel = level;
                loggedWaves = 0;
            }
            return loggedWaves++ < 24;
        }

        private static void Log(string stage, MeninaGroundWave wave)
        {
            var animator = wave.Animator;
            var sprite = wave.SpriteRenderer;
            var pose = animator != null && animator.isActiveAndEnabled && animator.layerCount > 0
                ? animator.GetCurrentAnimatorStateInfo(0) : default;
            var point = sprite != null ? sprite.bounds.center : wave.transform.position;
            Camera camera = Camera.main;
            Vector3 viewport = camera != null ? camera.WorldToViewportPoint(point) : Vector3.zero;
            ModLog.Info($"[CoopGuardainfante] {stage} wave={wave.GetInstanceID()} scene={Core.LevelManager.currentLevel.LevelName} " +
                $"controller={animator?.runtimeAnimatorController?.name} state={pose.fullPathHash} time={pose.normalizedTime:F2} " +
                $"sprite={sprite?.sprite?.name} enabled={sprite?.enabled} visible={sprite?.isVisible} alpha={sprite?.color.a} " +
                $"layer={sprite?.sortingLayerName}/{sprite?.sortingOrder} viewport={viewport}");
        }
    }
}

