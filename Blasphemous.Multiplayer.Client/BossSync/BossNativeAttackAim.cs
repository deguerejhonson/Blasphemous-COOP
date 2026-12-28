using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Blasphemous.Multiplayer.Client.Players;
using Blasphemous.Multiplayer.Common;
using Framework.FrameworkCore;
using Framework.Managers;
using Gameplay.GameControllers.Bosses.Amanecidas;
using Gameplay.GameControllers.Bosses.PontiffHusk;
using Gameplay.GameControllers.Enemies.Framework.IA;
using Gameplay.GameControllers.Entities;
using Gameplay.GameControllers.Penitent;
using HarmonyLib;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.BossSync;

[HarmonyPatch]
internal static class BossNativeAttackAim
{
    private const BindingFlags Nested = BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly Dictionary<Enemy, BossAttackAim> Aims = new();
    private static readonly AccessTools.FieldRef<AmanecidasBehaviour, EnemyAction> AmanecidaAction =
        AccessTools.FieldRefAccess<AmanecidasBehaviour, EnemyAction>("currentAction");
    private static readonly AccessTools.FieldRef<PontiffHuskBossBehaviour, EnemyAction> SentinelAction =
        AccessTools.FieldRefAccess<PontiffHuskBossBehaviour, EnemyAction>("currentAction");
    private static readonly FieldInfo ActionOwner = AccessTools.DeclaredField(typeof(EnemyAction), "owner");
    private static readonly MethodInfo NativePosition = AccessTools.Method(typeof(Penitent), nameof(Penitent.GetPosition));
    private static readonly MethodInfo NativeOrientation = AccessTools.Method(typeof(Penitent), nameof(Penitent.GetOrientation));
    private static readonly MethodInfo LocalPenitent = AccessTools.PropertyGetter(typeof(LogicManager), "Penitent");
    private static readonly MethodInfo ComponentTransform = AccessTools.PropertyGetter(typeof(Component), "transform");
    private static readonly MethodInfo TransformPosition = AccessTools.PropertyGetter(typeof(Transform), "position");

    internal static BossAttackAim? Capture(Enemy actor, GameObject target)
    {
        if (actor is not (Amanecidas or PontiffHuskBoss))
            return null;

        if (target != null && target.GetComponent<OtherPlayerScript>() is OtherPlayerScript player &&
            player.CharacterRenderer != null)
        {
            var position = target.transform.position;
            return new BossAttackAim(position.x, position.y, position.z, player.IsFacingRight);
        }
        var penitent = Core.Logic?.Penitent;
        if (penitent == null)
            return null;

        var point = penitent.GetPosition();
        return new BossAttackAim(point.x, point.y, point.z, penitent.GetOrientation() == EntityOrientation.Right);
    }

    internal static void Set(Enemy actor, BossAttackAim? aim)
    {
        if (aim.HasValue)
            Aims[actor] = aim.Value;
        else
            Aims.Remove(actor);
    }

    internal static void ClearRoom() => Aims.Clear();

    private static IEnumerable<MethodBase> TargetMethods()
    {
        foreach (var type in new[] { typeof(AmanecidasBehaviour), typeof(PontiffHuskBossBehaviour) })
        {
            foreach (var method in AccessTools.GetDeclaredMethods(type))
                if (!method.IsStatic && IsAimMethod(method.Name) && ReadsLocalAim(method))
                    yield return method;

            foreach (var action in type.GetNestedTypes(Nested))
            {
                if (!typeof(EnemyAction).IsAssignableFrom(action) ||
                    (type == typeof(PontiffHuskBossBehaviour) && action.Name != "BlastsAttack_EnemyAction"))
                    continue;

                foreach (var method in AccessTools.GetDeclaredMethods(action))
                    if (!method.IsStatic && ReadsLocalAim(method))
                        yield return method;

                foreach (var iterator in action.GetNestedTypes(Nested))
                    if (AccessTools.DeclaredField(iterator, "$this")?.FieldType == action &&
                        AccessTools.DeclaredMethod(iterator, "MoveNext") is MethodInfo moveNext && ReadsLocalAim(moveNext))
                        yield return moveNext;
            }
        }
    }

    private static bool IsAimMethod(string name) =>
        name.StartsWith("LaunchAction_", StringComparison.Ordinal) || name.StartsWith("LaunchComboAction_", StringComparison.Ordinal) ||
        name == "GetDirToPenitent" || name == "LookAtPenitent" || name == "GetTargetPosition" ||
        name == "GetPointBelowPenitent" || name == "IsPenitentInTop" || name == "JumpSmashAttack" || name == "ForceTurnAround";

    private static bool ReadsLocalAim(MethodBase method) =>
        EnemyNativeEffects.CallsMethod(method, called => called == LocalPenitent ||
            called == NativePosition || called == NativeOrientation);

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
    {
        var code = new List<CodeInstruction>(instructions);
        var type = __originalMethod.DeclaringType;
        var iteratorOwner = AccessTools.DeclaredField(type, "$this");
        var position = AccessTools.DeclaredMethod(typeof(BossNativeAttackAim), nameof(ResolvePosition));
        var orientation = AccessTools.DeclaredMethod(typeof(BossNativeAttackAim), nameof(ResolveOrientation));
        for (int i = 0; i < code.Count; i++)
        {
            var instruction = code[i];
            yield return instruction;
            bool readsPosition = instruction.Calls(NativePosition) ||
                (i >= 2 && instruction.Calls(TransformPosition) && code[i - 1].Calls(ComponentTransform) &&
                 code[i - 2].Calls(LocalPenitent));
            if (!readsPosition && !instruction.Calls(NativeOrientation))
                continue;

            yield return new CodeInstruction(OpCodes.Ldarg_0);
            if (iteratorOwner != null)
                yield return new CodeInstruction(OpCodes.Ldfld, iteratorOwner);
            if (iteratorOwner != null || typeof(EnemyAction).IsAssignableFrom(type))
                yield return new CodeInstruction(OpCodes.Ldfld, ActionOwner);
            yield return new CodeInstruction(OpCodes.Call, readsPosition ? position : orientation);
        }
    }

    private static Vector3 ResolvePosition(Vector3 native, EnemyBehaviour behaviour)
    {
        if (TryGetAim(behaviour, out var aim))
            return new Vector3(aim.X, aim.Y, aim.Z);
        var actor = GetActor(behaviour);
        return IsSharedCombat(actor) && actor.Target != null ? actor.Target.transform.position : native;
    }

    private static EntityOrientation ResolveOrientation(EntityOrientation native, EnemyBehaviour behaviour) =>
        TryGetAim(behaviour, out var aim) ? (aim.FacingRight ? EntityOrientation.Right : EntityOrientation.Left) : native;

    private static Enemy GetActor(EnemyBehaviour behaviour) => behaviour switch
    {
        AmanecidasBehaviour amanecida => amanecida.Amanecidas,
        PontiffHuskBossBehaviour sentinel => sentinel.PontiffHuskBoss,
        _ => null
    };

    private static bool TryGetAim(EnemyBehaviour behaviour, out BossAttackAim aim)
    {
        aim = default;
        var actor = GetActor(behaviour);
        if (actor == null || !Aims.TryGetValue(actor, out aim) || !IsSharedCombat(actor))
            return false;
        var action = behaviour switch
        {
            AmanecidasBehaviour amanecida => AmanecidaAction(amanecida),
            PontiffHuskBossBehaviour sentinel => SentinelAction(sentinel),
            _ => null
        };
        return BossChoreographySync.IsLaunching(behaviour) || (action != null && !action.Finished);
    }

    private static bool IsSharedCombat(Enemy actor) => actor != null && !actor.Dead &&
        Main.Multiplayer?.NetworkManager.IsConnected == true && !BossNativePresentation.IsPlaying(actor) &&
        Main.Multiplayer.BossSyncManager.FindChoreographyEncounter(actor)?.IsFightStarted == true;
}
