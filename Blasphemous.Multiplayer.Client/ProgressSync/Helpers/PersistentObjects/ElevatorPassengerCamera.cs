using Blasphemous.ModdingAPI;
using Com.LuisPedroFonseca.ProCamera2D;
using Framework.Managers;
using HarmonyLib;
using UnityEngine;
using Penitent = Gameplay.GameControllers.Penitent.Penitent;

namespace Blasphemous.Multiplayer.Client.ProgressSync.Helpers.PersistentObjects;

[HarmonyPatch(typeof(ProCamera2DGeometryBoundaries), nameof(ProCamera2DGeometryBoundaries.AdjustDelta))]
internal static class ElevatorPassengerCamera
{
    private const string ShaftCabinId = "780be3ad-ee33-4d32-a212-36606bdd1e5a";
    private const float LandingFollowTimeout = 1.25f;
    private static Penitent _passenger;
    private static string _room;
    private static ProCamera2D _camera;
    private static ProCamera2DGeometryBoundaries _geometry;
    private static float _landingDeadline;

    internal static void Begin(Penitent player, string room, string cabinId)
    {
        // The cabin control in these rooms disables its shaft's abyss bounds.
        if (room is not ("D01Z05S25" or "D04Z02S24") || cabinId != ShaftCabinId)
            return;
        var manager = player.CameraManager;
        if (manager?.ProCamera2DGeometryBoundaries == null || manager.ProCamera2D == null)
            return;

        _passenger = player;
        _room = room;
        _camera = manager.ProCamera2D;
        _geometry = manager.ProCamera2DGeometryBoundaries;
        _landingDeadline = 0f;
        ModLog.Info($"[CoopDiag][Elevator] scene={room} camera=passenger-follow cabin={cabinId}");
    }

    internal static void End(bool arrived)
    {
        if (_geometry == null || !arrived)
        {
            Clear("interrupted");
            return;
        }
        // The camera can still be below the last shaft boundary when the cabin stops.
        _landingDeadline = Time.time + LandingFollowTimeout;
    }

    private static bool Prefix(ProCamera2DGeometryBoundaries __instance, Vector3 __1, ref Vector3 __result)
    {
        if (__instance != _geometry || _camera == null)
            return true;
        var level = Core.LevelManager;
        if (_passenger == null || _passenger.Dead || Core.Logic?.Penitent != _passenger ||
            level?.InsideChangeLevel != false || level.currentLevel?.LevelName != _room)
        {
            Clear("room-or-player-changed");
            return true;
        }
        var target = _camera.GetCameraTarget(_passenger.transform);
        if (target == null || _camera.CameraTargets.Count != 1 || !_camera.FollowVertical ||
            _passenger.CameraManager.ZoomActive)
            return true;

        if (_landingDeadline > 0f)
        {
            bool framed = IsLandingFramed(_camera, _passenger.CameraManager.ProCamera2DNumericBoundaries, target);
            if (framed || Time.time >= _landingDeadline)
            {
                Clear(framed ? "landing-framed" : "landing-timeout");
                return true;
            }
        }

        // Leave the room's numeric bounds and the camera's normal target in place.
        __result = __1;
        return false;
    }

    private static bool IsLandingFramed(ProCamera2D camera, ProCamera2DNumericBoundaries bounds, CameraTarget target)
    {
        float center = target.TargetTransform.position.y + target.TargetOffset.y + camera.OverallOffset.y;
        float halfHeight = camera.ScreenSizeInWorldCoordinates.y * 0.5f;
        if (bounds != null && bounds.enabled && bounds.UseNumericBoundaries)
        {
            if (bounds.UseTopBoundary)
                center = Mathf.Min(center, bounds.TopBoundary - halfHeight);
            if (bounds.UseBottomBoundary)
                center = Mathf.Max(center, bounds.BottomBoundary + halfHeight);
        }
        return Mathf.Abs(camera.transform.position.y - center) <= 0.5f;
    }

    private static void Clear(string reason)
    {
        if (_room != null)
            ModLog.Info($"[CoopDiag][Elevator] scene={_room} camera=room-bounds reason={reason}");
        _passenger = null;
        _room = null;
        _camera = null;
        _geometry = null;
        _landingDeadline = 0f;
    }
}
