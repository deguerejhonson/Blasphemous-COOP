using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Framework.Managers;
using Gameplay.GameControllers.Bosses.Crisanta;
using Gameplay.GameControllers.Bosses.EcclesiaBros.Esdras;
using Gameplay.GameControllers.Bosses.EcclesiaBros.Perpetua;
using Gameplay.GameControllers.Bosses.Isidora;
using Gameplay.GameControllers.Bosses.PontiffGiant;
using Gameplay.GameControllers.Bosses.PontiffOldman;
using Gameplay.GameControllers.Bosses.Snake;
using Gameplay.GameControllers.Entities;
using HarmonyLib;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.BossSync;

[HarmonyPatch]
internal static class BossChoreographyTargetPatch
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        var types = new[]
        {
            typeof(EsdrasBehaviour), typeof(PerpetuaBehaviour), typeof(CrisantaBehaviour), typeof(PontiffOldmanBehaviour),
            typeof(PontiffGiantBehaviour), typeof(IsidoraBehaviour), typeof(SnakeBehaviour)
        };
        foreach (var type in types)
            foreach (var method in AccessTools.GetDeclaredMethods(type))
                if (method.Name == "LookAtPenitent" || method.Name == "GetDirToPenitent" ||
                    method.Name == "GetTargetPosition" || method.Name == "SpawnNewCharger" ||
                    (type == typeof(PerpetuaBehaviour) && (method.Name == "OnUpdate" || method.Name == "get_GetDashDir")) ||
                    (type == typeof(CrisantaBehaviour) && (method.Name == "DistanceToPenitent" ||
                        method.Name == "IsPenitentClose" || method.Name == "IsPenitentCloseToCenter" ||
                        method.Name == "RightBlinkDiagonalSlash" || method.Name == "LeftBlinkDiagonalSlash" ||
                        method.Name == "BlinkSlashEnds")))
                    yield return method;

        foreach (var iterator in typeof(PerpetuaBehaviour).GetNestedTypes(BindingFlags.NonPublic))
            if (iterator.Name.StartsWith("<PrepareSpearDash>", System.StringComparison.Ordinal) &&
                AccessTools.DeclaredField(iterator, "$this")?.FieldType == typeof(PerpetuaBehaviour) &&
                AccessTools.DeclaredMethod(iterator, "MoveNext") is MethodInfo moveNext)
                yield return moveNext;
    }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code, MethodBase __originalMethod)
    {
        var instructions = new List<CodeInstruction>(code);
        var penitent = AccessTools.PropertyGetter(typeof(LogicManager), "Penitent");
        var transform = AccessTools.PropertyGetter(typeof(Component), "transform");
        var position = AccessTools.PropertyGetter(typeof(Transform), "position");
        var targetPosition = AccessTools.DeclaredMethod(typeof(BossChoreographyTargetPatch), nameof(GetCombatTargetPosition));
        var ownerField = __originalMethod.DeclaringType?.DeclaringType == typeof(PerpetuaBehaviour)
            ? AccessTools.DeclaredField(__originalMethod.DeclaringType, "$this") : null;

        for (int i = 0; i < instructions.Count; i++)
        {
            var instruction = instructions[i];
            yield return instruction;
            if (i >= 2 && instruction.Calls(position) && instructions[i - 1].Calls(transform) &&
                instructions[i - 2].Calls(penitent))
            {
                yield return new CodeInstruction(OpCodes.Ldarg_0);
                if (ownerField != null)
                    yield return new CodeInstruction(OpCodes.Ldfld, ownerField);
                yield return new CodeInstruction(OpCodes.Call, targetPosition);
            }
        }
    }

    private static Vector3 GetCombatTargetPosition(Vector3 nativePosition, Component behaviour)
    {
        var multiplayer = Main.Multiplayer;
        if (multiplayer?.NetworkManager.IsConnected != true || EnemyNativeEffects.FindOwner(behaviour) is not Enemy boss ||
            boss.Dead || BossNativePresentation.IsPlaying(boss) || boss.Target == null)
            return nativePosition;
        var fight = boss is Perpetua partner ? EsdrasSync.FindPartnerFight(partner)
            : multiplayer.BossSyncManager.FindChoreographyEncounter(boss);
        if (fight?.IsFightStarted != true)
            return nativePosition;
        return boss.Target.transform.position;
    }
}
