using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Gameplay.GameControllers.Bosses.HighWills.Attack;
using Gameplay.GameControllers.Bosses.PietyMonster.Attack;
using Gameplay.GameControllers.Bosses.PietyMonster.ThornProjectile;
using Gameplay.GameControllers.Bosses.Quirce.Attack;
using Gameplay.GameControllers.Camera;
using Gameplay.GameControllers.Enemies.JarThrower.Attack;
using Gameplay.GameControllers.Entities;
using Gameplay.GameControllers.Environment.MovingPlatforms;
using HarmonyLib;
using Tools.Audio;
using Tools.Level;
using Tools.UI;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.Players;

// Let native enemy sensors and shared triggers see the real Penitent tag.
// Only the methods below assume a tag match identifies the local player or
// a complete Entity. Keep their old non-player branches for the remote body.
[HarmonyPatch]
internal static class RemotePenitentTag
{
    internal const string Player = "Penitent";
    internal const string Inactive = "Untagged";

    private static IEnumerable<MethodBase> TargetMethods()
    {
        // These callbacks read Core.Logic.Penitent or dereference an Entity.
        // JarContact already relays the hit and needs the native crash branch.
        yield return AccessTools.DeclaredMethod(typeof(RangedMine), "OnTriggerEnter2D");
        yield return AccessTools.DeclaredMethod(typeof(PietyBush), "OnTriggerEnter2D");
        yield return AccessTools.DeclaredMethod(typeof(ThornProjectile), "AttackAreaOnEnter");
        yield return AccessTools.DeclaredMethod(typeof(BossInstantProjectileAttack), "DamageArea");
        yield return AccessTools.DeclaredMethod(typeof(JarWeapon), "OnEnter");

        // Local prompts, inventory, audio listener, camera and platform footing.
        yield return AccessTools.DeclaredMethod(typeof(Interactable), "SensorTriggerStay");
        yield return AccessTools.DeclaredMethod(typeof(ItemTester), "OnTriggerEnter2D");
        yield return AccessTools.DeclaredMethod(typeof(CameraPlayerOffset), "SetCameraTarget");
        yield return AccessTools.DeclaredMethod(typeof(HighWillsLevelScrollManager), "OnTriggerEnter2D");
        yield return AccessTools.DeclaredMethod(typeof(PontiffHuskLevelScrollManager), "OnTriggerEnter2D");
        foreach (var type in new[] { typeof(AudioTool), typeof(SceneAudioModifer),
                     typeof(StraightMovingPlatform), typeof(WaypointsMovingPlatform) })
        {
            yield return AccessTools.DeclaredMethod(type, "OnTriggerEnter2D");
            yield return AccessTools.DeclaredMethod(type, "OnTriggerExit2D");
        }
        yield return AccessTools.DeclaredMethod(typeof(WaypointsMovingPlatform), "OnTriggerStay2D");
    }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var signature = new[] { typeof(string) };
        var component = AccessTools.Method(typeof(Component), nameof(Component.CompareTag), signature);
        var gameObject = AccessTools.Method(typeof(GameObject), nameof(GameObject.CompareTag), signature);
        var tag = AccessTools.PropertyGetter(typeof(Component), nameof(Component.tag));
        foreach (var instruction in instructions)
        {
            string replacement = instruction.Calls(component) ? nameof(MatchesComponent) :
                instruction.Calls(gameObject) ? nameof(MatchesObject) :
                instruction.Calls(tag) ? nameof(CameraTag) : null;
            if (replacement != null)
            {
                instruction.opcode = OpCodes.Call;
                instruction.operand = AccessTools.DeclaredMethod(typeof(RemotePenitentTag), replacement);
            }
            yield return instruction;
        }
    }

    // CollisionSensor also notifies enemy AI. Its audio and prompt listeners
    // receive no collider argument, so keep the contact context only during dispatch.
    [HarmonyPatch]
    private static class SensorContact
    {
        internal static bool Remote;

        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(CollisionSensor), "OnTriggerEnter2D");
            yield return AccessTools.DeclaredMethod(typeof(CollisionSensor), "OnTriggerExit2D");
        }

        private static void Prefix(Collider2D __0, out bool __state)
        {
            __state = Remote;
            Remote = __0 != null && __0.CompareTag(Player) && __0.GetComponent<OtherPlayerScript>() != null;
        }

        private static void Finalizer(bool __state) => Remote = __state;
    }

    [HarmonyPatch]
    private static class LocalSensorListeners
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(AreaModifier), "OnPenitentEnter");
            yield return AccessTools.DeclaredMethod(typeof(AreaModifier), "OnPenitentExit");
            yield return AccessTools.DeclaredMethod(typeof(InputNotifier), "ShowNotification");
            yield return AccessTools.DeclaredMethod(typeof(InputNotifier), "HideNotification");
        }

        private static bool Prefix() => !SensorContact.Remote;
    }

    private static bool MatchesComponent(Component body, string tag) =>
        MatchesObject(body.gameObject, tag);

    private static bool MatchesObject(GameObject body, string tag) =>
        body.CompareTag(tag) && (tag != Player || body.GetComponent<OtherPlayerScript>() == null);

    private static string CameraTag(Component body) =>
        body.GetComponent<OtherPlayerScript>() != null ? Inactive : body.tag;
}
