using System;
using System.Collections.Generic;
using System.Linq;
using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Common;
using Framework.Managers;
using Gameplay.GameControllers.Environment.MovingPlatforms;
using HarmonyLib;
using UnityEngine;
using PenitentOnElevator = Tools.PlayMaker.Action.PenitentOnElevator;
using NativeElevator = Gameplay.GameControllers.Environment.Elevator.Elevator;

namespace Blasphemous.Multiplayer.Client.ProgressSync.Helpers.PersistentObjects;

[HarmonyPatch]
internal static class ElevatorDiagnostics
{
    private static readonly Dictionary<StraightMovingPlatform, Vector3> CabinDestinations = new();

    internal static void ClearRoomState() => CabinDestinations.Clear();

    [HarmonyPostfix]
    [HarmonyPatch(typeof(NativeElevator), "MoveToFloor", new[] { typeof(int) })]
    private static void AfterFloorRequest(NativeElevator __instance, int __0)
    {
        if (!IsConnected())
            return;

        var floors = __instance.Floors;
        string destinations = floors == null ? "" : string.Join(",",
            floors.Select(floor => $"{floor.Order}:{floor.OnDestination}").ToArray());
        Write(__instance, $"request={__0} running={__instance.IsRunning} floors=[{destinations}]");
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(NativeElevator), "OnMoveStart")]
    private static void AfterMoveStart(NativeElevator __instance)
    {
        if (IsConnected())
            Write(__instance, "movement=start");
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(NativeElevator), "OnMoveStop")]
    private static void AfterMoveStop(NativeElevator __instance)
    {
        if (IsConnected())
            Write(__instance, "movement=stop");
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(StraightMovingPlatform), "PlayMovementLoopFx")]
    private static void AfterCabinStarts(StraightMovingPlatform __instance, Vector3 ____destination)
    {
        if (IsConnected() && IsTrackedCabin(__instance))
            CabinDestinations[__instance] = ____destination;
        WriteCabin(__instance, $"movement=start destination={____destination.ToString("F3")}");
        WorldMovementSync.OnCabinStarted(__instance, ____destination);
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(StraightMovingPlatform), "SetMotionConstraints")]
    private static void AfterCabinArrives(StraightMovingPlatform __instance)
    {
        if (!CabinDestinations.TryGetValue(__instance, out var target) ||
            (__instance.transform.position - target).sqrMagnitude > 0.000001f)
            return;

        CabinDestinations.Remove(__instance);
        WriteCabin(__instance, "movement=arrived");
        WorldMovementSync.SendCabinArrival(__instance);
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(PenitentOnElevator), nameof(PenitentOnElevator.OnEnter))]
    private static bool BeforeRiderChangesParent(PenitentOnElevator __instance)
    {
        if (!WorldMovementSync.ManagesArrivalRider)
            return true;
        // The transferred rider is already assigned to the synchronized cabin.
        __instance.Finish();
        return false;
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(PenitentOnElevator), nameof(PenitentOnElevator.OnEnter))]
    private static void AfterRiderChangesParent(PenitentOnElevator __instance, bool __runOriginal)
    {
        if (!__runOriginal)
            return;
        WorldMovementSync.OnNativePassengerState();
        if (!IsConnected() || !IsTestRoom())
            return;

        var penitent = Core.Logic?.Penitent;
        if (penitent != null)
            ModLog.Info($"[CoopDiag][Elevator] {SceneTime()} riderParent={penitent.transform.parent?.name} " +
                $"riderPosition={penitent.transform.position.ToString("F3")} " +
                $"playerPhysics={__instance.enablePenitentPhysics?.Value}");
    }

    internal static void RecordControl(string control, string persistentId)
    {
        if (IsConnected())
            ModLog.Info($"[CoopDiag][Elevator] {SceneTime()} control={control} id={persistentId}");
    }

    private static bool IsConnected() => Main.Multiplayer?.NetworkManager?.IsConnected == true;

    private static bool IsTestRoom()
    {
        string room = Core.LevelManager?.currentLevel?.LevelName;
        return ElevatorState.HasObjects(room);
    }

    private static bool IsTrackedCabin(StraightMovingPlatform cabin)
    {
        string room = Core.LevelManager?.currentLevel?.LevelName;
        return ElevatorState.IsCabin(ElevatorState.Find(room, cabin.GetPersistenID())) &&
            BreakableSyncManager.IsRoomLayer(room, cabin.gameObject.scene.name);
    }

    private static void WriteCabin(StraightMovingPlatform cabin, string message)
    {
        if (!IsConnected() || !IsTrackedCabin(cabin))
            return;

        ModLog.Info($"[CoopDiag][Elevator] {SceneTime()} cabin={cabin.name} id={cabin.GetPersistenID()} " +
            $"position={cabin.transform.position.ToString("F3")} {message}");
    }

    private static void Write(NativeElevator elevator, string message)
    {
        ModLog.Info($"[CoopDiag][Elevator] {SceneTime()} object={elevator.name} " +
            $"position={elevator.transform.position.ToString("F3")} {message}");
    }

    private static string SceneTime() =>
        $"scene={Core.LevelManager?.currentLevel?.LevelName} frame={UnityEngine.Time.frameCount}";
}
