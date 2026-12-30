using Blasphemous.Multiplayer.Client.Audio;
using Blasphemous.ModdingAPI;
using Framework.Managers;
using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Tools.Level.Actionables;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.ProgressSync.Helpers.PersistentObjects;

[HarmonyPatch]
internal static class SnowPlatformDiagnostics
{
    [HarmonyPostfix]
    [HarmonyPatch(typeof(ElusivePlatform), "DisappearDeco")]
    private static void AfterCollapseScheduled(ElusivePlatform __instance)
    {
        Write(__instance, $"collapse=scheduled remain={__instance.RemainTime:F2} recover={__instance.RecoverTime:F2}");
        WorldMovementSync.SendCollapse(__instance, decorative: true);
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(ElusivePlatform), "DisappearLayout")]
    private static void AfterLayoutCollapse(ElusivePlatform __instance) =>
        WorldMovementSync.SendCollapse(__instance, decorative: false);

    [HarmonyPostfix]
    [HarmonyPatch(typeof(ElusivePlatform), "EnableGrabColliders")]
    private static void AfterCollisionChanged(ElusivePlatform __instance, Collider2D ____collider)
    {
        if (____collider != null)
            Write(__instance, $"collisionEnabled={____collider.enabled}");
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(ElusivePlatform), "PlayFxAudio")]
    private static void AfterSound(ElusivePlatform __instance, string __0)
    {
        Write(__instance, $"sound={__0}");
#if COOP_DEBUG_TOOLS
        if (EnemySync.CanShareAudio)
        {
            Camera camera = Camera.main;
            Vector3 position = __instance.transform.position;
            Vector3 viewport = camera != null ? camera.WorldToViewportPoint(position) : Vector3.zero;
            ModLog.Info($"[CoopDiag][Platform audio] source=ElusivePlatform event={__0} " +
                $"emitter=platform object={__instance.name} position={position.ToString("F3")} " +
                $"viewport={viewport.ToString("F3")} universalSpatialRule={UsesUniversalAudio(__0)}");
        }
#endif
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(ElusivePlatform), "PlayFxAudio")]
    private static bool PlayPlatformAudio(ElusivePlatform __instance, string __0) =>
        !EnemySync.CanShareAudio || !UsesUniversalAudio(__0) ||
        !PlayerAudioSyncManager.PlaySpatialKey(__0, __instance.transform.position);

    private static bool UsesUniversalAudio(string eventKey) =>
        !string.IsNullOrEmpty(eventKey) &&
        (eventKey.EndsWith("STEP", StringComparison.Ordinal) ||
         eventKey.EndsWith("COLLAPSE", StringComparison.Ordinal));

    [HarmonyPatch]
    private static class CollapseAudioVisibility
    {
        private static MethodBase TargetMethod() =>
            AccessTools.EnumeratorMoveNext(AccessTools.DeclaredMethod(typeof(ElusivePlatform), "DisappearDeco"));

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var visible = AccessTools.PropertyGetter(typeof(Renderer), "isVisible");
            var hear = AccessTools.DeclaredMethod(typeof(CollapseAudioVisibility), nameof(ShouldPlay));
            foreach (var instruction in instructions)
            {
                yield return instruction;
                if (instruction.Calls(visible))
                    yield return new CodeInstruction(OpCodes.Call, hear);
            }
        }

        private static bool ShouldPlay(bool visible) => visible || EnemySync.CanShareAudio;
    }

    private static void Write(ElusivePlatform platform, string message)
    {
        if (Main.Multiplayer?.NetworkManager?.IsConnected != true ||
            Core.LevelManager?.currentLevel?.LevelName != "D02Z02S01" ||
            !platform.name.StartsWith("GEO_ElusiveBlock_Deco_SnowyWood (64x32)", StringComparison.Ordinal))
            return;

        ModLog.Info($"[CoopDiag][Platform] scene={platform.gameObject.scene.name} frame={Time.frameCount} " +
            $"object={platform.name} position={platform.transform.position.ToString("F3")} {message}");
    }
}
