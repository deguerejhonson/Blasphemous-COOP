using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Framework.FrameworkCore;
using Gameplay.GameControllers.Entities;
using Gameplay.GameControllers.Entities.Audio;
using HarmonyLib;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client;

[HarmonyPatch]
internal static class EnemyAudioVisibility
{
    private static Enemy _enemy;
    internal static Enemy Owner => _enemy;
    private static readonly MethodInfo RendererVisible = AccessTools.PropertyGetter(typeof(Renderer), "isVisible");
    private static readonly MethodInfo StatusVisible = AccessTools.PropertyGetter(typeof(EntityStatus), "IsVisibleOnCamera");
    private static readonly MethodInfo ViewportPoint = AccessTools.Method(typeof(Camera), "WorldToViewportPoint", new[] { typeof(Vector3) });
    private static readonly MethodInfo ExplodingEnemyAppear = AccessTools.DeclaredMethod(
        typeof(Gameplay.GameControllers.Enemies.ExplodingEnemy.Audio.ExplodingEnemyAudio), "Appear");
    private static readonly MethodInfo ResolveVisibility = AccessTools.DeclaredMethod(typeof(EnemyAudioVisibility), nameof(UseRoomAudio));
    private static readonly MethodInfo ResolveViewport = AccessTools.DeclaredMethod(typeof(EnemyAudioVisibility), nameof(UseRoomAudioViewport));

    private static IEnumerable<MethodBase> TargetMethods()
    {
        foreach (var type in AccessTools.GetTypesFromAssembly(typeof(Enemy).Assembly))
        {
            if (type.ContainsGenericParameters)
                continue;
            string namespaceName = type.Namespace ?? string.Empty;
            bool enemyType = namespaceName.StartsWith("Gameplay.GameControllers.Enemies.", StringComparison.Ordinal);
            bool audio = type == typeof(EntityAudio) || type == typeof(DemakeEnemyAudio) ||
                (typeof(EntityAudio).IsAssignableFrom(type) && (enemyType ||
                 namespaceName.StartsWith("Gameplay.GameControllers.Bosses.", StringComparison.Ordinal)));
            bool animationCue = enemyType &&
                (type.Name == "AcolyteAttackAnimations" || type.Name == "AcolyteMoveAnimations" ||
                 type.Name == "FlagellantAttackAnimations" || type.Name == "FlagellantMoveAnimations" ||
                 type.Name == "StonerAnimatorBridge");
            bool projectileAudio = type.FullName == "Gameplay.GameControllers.Enemies.BellGhost.ProjectileWeapon";
            if (!audio && !animationCue && !projectileAudio)
                continue;

            foreach (var method in AccessTools.GetDeclaredMethods(type))
            {
                if (method.IsStatic || method.IsAbstract || method.ContainsGenericParameters)
                    continue;
                if ((audio || (animationCue && method.Name.StartsWith("Play", StringComparison.Ordinal)) ||
                     (projectileAudio && method.Name == "PlayFlightFx")) &&
                    (method == ExplodingEnemyAppear || EnemyNativeEffects.CallsMethod(method, IsAudioVisibilityCheck)))
                    yield return method;
            }
        }
    }

    private static bool IsAudioVisibilityCheck(MethodBase method) =>
        method == RendererVisible || method == StatusVisible ||
        (method is MethodInfo info && info.Name == "IsVisible" && info.ReturnType == typeof(bool) &&
         typeof(Enemy).IsAssignableFrom(info.DeclaringType) && info.GetParameters().Length == 0);

    private static void Prefix(Component __instance, out Enemy __state)
    {
        __state = _enemy;
        _enemy = null;
        if (!EnemySync.CanShareAudio)
            return;
        _enemy = EnemyNativeEffects.FindOwner(__instance);
        string namespaceName = __instance.GetType().Namespace ?? string.Empty;
        bool enemyAudio = namespaceName.StartsWith("Gameplay.GameControllers.Enemies.", StringComparison.Ordinal) ||
            namespaceName.StartsWith("Gameplay.GameControllers.Bosses.", StringComparison.Ordinal);
        if (_enemy == null && (__instance is not EntityAudio || enemyAudio))
            _enemy = EnemyNativeEffects.Owner;
    }

    private static void Finalizer(Enemy __state) => _enemy = __state;

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
    {
        foreach (var instruction in instructions)
        {
            yield return instruction;
            if (instruction.operand is MethodInfo method && IsAudioVisibilityCheck(method) && instruction.Calls(method))
                yield return new CodeInstruction(OpCodes.Call, ResolveVisibility);
            else if (__originalMethod == ExplodingEnemyAppear && instruction.Calls(ViewportPoint))
                yield return new CodeInstruction(OpCodes.Call, ResolveViewport);
        }
    }

    internal static bool MixesLocally(Enemy source) =>
        EnemySync.IsAuthoritativeEnemy(source) && !EnemySync.IsMirroredEnemy(source);

    private static bool UseRoomAudio(bool visible) =>
        _enemy == null ? visible : !EnemySync.IsMirroredEnemy(_enemy);

    private static Vector3 UseRoomAudioViewport(Vector3 viewport)
    {
        if (_enemy == null)
            return viewport;
        return EnemySync.IsMirroredEnemy(_enemy) ? Vector3.zero : new Vector3(0.5f, 0.5f, 1f);
    }
}
