using System;
using Blasphemous.Multiplayer.Common;
using DG.Tweening;
using Framework.Managers;
using Framework.Util;
using HarmonyLib;
using Tools.Level.Interactables;
using UnityEngine;
using NativeElevator = Gameplay.GameControllers.Environment.Elevator.Elevator;

namespace Blasphemous.Multiplayer.Client.ProgressSync.Helpers.PersistentObjects;

[HarmonyPatch]
internal static class MultiFloorElevatorSync
{
    private const string ReservationBlocker = "CoopRooftopReservation";
    private const float RequestTimeout = 5f;

    private static readonly AccessTools.FieldRef<NativeElevator, NativeElevator.Floor> CurrentFloor =
        AccessTools.FieldRefAccess<NativeElevator, NativeElevator.Floor>("_currentFloor");
    private static readonly AccessTools.FieldRef<NativeElevator, System.Collections.Generic.Dictionary<int, Vector2>> Positions =
        AccessTools.FieldRefAccess<NativeElevator, System.Collections.Generic.Dictionary<int, Vector2>>("_floorPositions");
    private static readonly AccessTools.FieldRef<Lever, Animator> LeverAnimator =
        AccessTools.FieldRefAccess<Lever, Animator>("interactableAnimator");

    private static UniversalWorldSync.RooftopState _state;
    private static NativeElevator _elevator;
    private static byte _requestedFloor, _requestedFrom;
    private static bool _requestPending, _requestSent, _applying, _releaseRejectedInput;
    private static float _deadline, _nextUpdate, _lastProgress;
    private static int _startedTrip, _restoredRevision;
    private static byte _appliedUnlocks;

    private static string Room => Core.LevelManager?.currentLevel?.LevelName;
    private static bool Watching => Main.Multiplayer.SpectatorCameraManager.IsViewingOtherRoom;

    internal static void ClearRoom()
    {
        ReleaseRequest();
        _state = default;
        _elevator = null;
        _releaseRejectedInput = false;
        _startedTrip = _restoredRevision = 0;
        _appliedUnlocks = 0;
        _nextUpdate = 0;
        _lastProgress = 0;
    }

    private static byte Find(string room, NativeElevator elevator) =>
        BreakableSyncManager.IsRoomLayer(room, elevator.gameObject.scene.name)
            ? ElevatorState.Find(room, elevator.GetComponent<UniqueId>()?.uniqueId)
            : ElevatorState.Unknown;

    [HarmonyPrefix, HarmonyPatch(typeof(NativeElevator), nameof(NativeElevator.MoveToFloor))]
    private static bool BeforeMove(NativeElevator __instance, int __0)
    {
        if (_applying || Main.Multiplayer?.NetworkManager?.IsConnected != true)
            return true;
        byte cabin = Find(Room, __instance);
        if (!ElevatorState.IsMultiFloor(cabin))
            return true;
        if (Watching || __0 < 0 || __0 > byte.MaxValue ||
            !ElevatorState.IsValidState(cabin, (byte)__0) || __instance.IsRunning ||
            DOTween.IsTweening(__instance.transform) || CurrentFloor(__instance).Order == __0)
            return false;
        if (_requestPending || _state.Trip != 0)
        {
            _releaseRejectedInput = true;
            return false;
        }

        _elevator = __instance;
        _requestedFloor = (byte)__0;
        _requestedFrom = (byte)CurrentFloor(__instance).Order;
        _requestPending = true;
        _requestSent = false;
        _deadline = Time.realtimeSinceStartup + RequestTimeout;
        Core.Input?.SetBlocker(ReservationBlocker, true);
        if (_state.Revision != 0)
            SendRequest(cabin);
        return false;
    }

    internal static bool CanUseControl(Lever lever)
    {
        byte index = ElevatorState.Find(Room, lever.GetPersistenID());
        return !ElevatorState.IsLever(index) || !ElevatorState.HasMultiFloor(Room) ||
            Main.Multiplayer.NetworkManager.IsConnected != true ||
            (!_requestPending && _state.Trip == 0 && !Watching);
    }

    internal static void Receive(byte[] data)
    {
        if (!ElevatorState.HasMultiFloor(Room) || !UniversalWorldSync.RooftopState.TryRead(data, out var state) ||
            state.Revision < _state.Revision)
            return;
        _state = state;
        if (state.Pilot)
            ReleaseRequest();
        else if (state.Denied)
        {
            _releaseRejectedInput = _requestPending;
            ReleaseRequest();
        }
    }

    internal static void Update(string room, float now)
    {
        byte cabin = UniversalWorldSync.RooftopCabin(room);
        if (cabin == ElevatorState.Unknown || now < _nextUpdate)
            return;
        _nextUpdate = now + 0.12f;

        if (_requestPending && now >= _deadline)
        {
            _releaseRejectedInput = true;
            ReleaseRequest();
        }
        if (_elevator == null)
            foreach (var candidate in UnityEngine.Object.FindObjectsOfType<NativeElevator>())
                if (Find(room, candidate) == cabin)
                {
                    _elevator = candidate;
                    break;
                }
        if (_elevator == null || !_elevator.isActiveAndEnabled || Positions(_elevator).Count == 0)
            return;

        if (_state.Revision == 0)
        {
            Main.Multiplayer.NetworkManager.SendUniversalWorldState(new[]
            {
                UniversalWorldSync.Rooftop, UniversalWorldSync.Ready, ReadNativeFloor()
            });
            return;
        }

        PublishUnlocks();
        if (_state.Trip == 0)
        {
            if (_elevator.IsRunning || DOTween.IsTweening(_elevator.transform))
                return;
            if (_restoredRevision != _state.Revision && RestoreFloor(cabin))
                _restoredRevision = _state.Revision;
            if (_releaseRejectedInput)
                ReleaseNativeWait();
            if (_requestPending && !_requestSent)
                SendRequest(cabin);
            return;
        }

        if (_startedTrip == _state.Trip)
        {
            if (_state.Pilot && _elevator.IsRunning)
                SendMotion(cabin);
            return;
        }
        if (_elevator.IsRunning || DOTween.IsTweening(_elevator.transform))
            return;
        StartTrip(cabin);
    }

    private static void SendRequest(byte cabin)
    {
        if (_requestedFrom != UniversalWorldSync.ProjectFloor(cabin, _state.Floor))
        {
            _releaseRejectedInput = true;
            ReleaseRequest();
            return;
        }
        _requestSent = true;
        Main.Multiplayer.NetworkManager.SendUniversalWorldState(new[]
        {
            UniversalWorldSync.Rooftop, UniversalWorldSync.Reserve, _requestedFrom, _requestedFloor
        });
    }

    private static void StartTrip(byte cabin)
    {
        byte origin = UniversalWorldSync.ProjectFloor(cabin, _state.Floor);
        byte target = UniversalWorldSync.ProjectFloor(cabin, _state.Destination);
        _startedTrip = _state.Trip;
        _lastProgress = 0;
        if (origin == target)
        {
            if (_state.Pilot)
                SendTrip(UniversalWorldSync.Arrive);
            return;
        }

        var positions = Positions(_elevator);
        if (!positions.TryGetValue(origin, out var start) || !positions.TryGetValue(target, out var end))
            return;

        SetFloor(cabin, _state.Floor);
        if (!_state.Pilot && _state.Progress > 0)
            Place(Vector2.Lerp(start, end, _state.Progress));

        _applying = true;
        try { _elevator.MoveToFloor(target); }
        finally { _applying = false; }
    }

    [HarmonyPostfix, HarmonyPatch(typeof(NativeElevator), "OnMoveStop")]
    private static void AfterMove(NativeElevator __instance)
    {
        if (__instance == _elevator && _state.Trip != 0 && _startedTrip == _state.Trip && _state.Pilot &&
            CurrentFloor(__instance).Order == UniversalWorldSync.ProjectFloor(_state.Cabin, _state.Destination))
            SendTrip(UniversalWorldSync.Arrive);
    }

    private static void SendMotion(byte cabin)
    {
        var positions = Positions(_elevator);
        if (!positions.TryGetValue(UniversalWorldSync.ProjectFloor(cabin, _state.Floor), out var start) ||
            !positions.TryGetValue(UniversalWorldSync.ProjectFloor(cabin, _state.Destination), out var end))
            return;
        Vector2 travel = end - start;
        if (travel.sqrMagnitude <= 0)
            return;
        float progress = Mathf.Clamp01(Vector2.Dot((Vector2)_elevator.transform.position - start, travel) / travel.sqrMagnitude);
        _lastProgress = Mathf.Max(_lastProgress, progress);
        SendTrip(UniversalWorldSync.Sample, _lastProgress);
    }

    private static void SendTrip(byte message, float? progress = null)
    {
        var data = new byte[progress.HasValue ? 10 : 6];
        data[0] = UniversalWorldSync.Rooftop;
        data[1] = message;
        Buffer.BlockCopy(BitConverter.GetBytes(_state.Trip), 0, data, 2, 4);
        if (progress.HasValue)
            Buffer.BlockCopy(BitConverter.GetBytes(progress.Value), 0, data, 6, 4);
        Main.Multiplayer.NetworkManager.SendUniversalWorldState(data);
    }

    private static byte ReadNativeFloor()
    {
        for (byte floor = 4; floor > 0; floor--)
            if (Core.Events.GetFlag(UniversalWorldSync.FloorFlag(floor)))
                return floor;
        return 0;
    }

    private static void PublishUnlocks()
    {
        byte added = (byte)(_state.Unlocks & ~_appliedUnlocks);
        if (added == 0)
            return;
        var progress = Main.Multiplayer.ProgressManager;
        bool previous = progress.BeginRemoteAction();
        try
        {
            for (int bit = 0; bit < 3; bit++)
            {
                string flag = UniversalWorldSync.UnlockFlag(bit);
                if ((added & (1 << bit)) != 0 && !Core.Events.GetFlag(flag))
                    Core.Events.SetFlag(flag, true, false);
            }
            _appliedUnlocks = _state.Unlocks;
        }
        finally
        {
            progress.EndRemoteAction(previous);
        }
    }

    private static bool RestoreFloor(byte cabin)
    {
        SetFloor(cabin, _state.Floor);
        if (!ElevatorState.IsInRoom(cabin, "D06Z01S01") || _state.Floor > 2)
            return true;

        bool upReady = false, downReady = false;
        foreach (var lever in UnityEngine.Object.FindObjectsOfType<Lever>())
        {
            if (!BreakableSyncManager.IsRoomLayer(Room, lever.gameObject.scene.name) ||
                LeverAnimator(lever)?.isInitialized != true || lever.BeingUsed)
                continue;
            switch (lever.GetPersistenID())
            {
                case "14b5e15b-2178-4677-8a54-468d5496037d":
                    SetLever(lever, UniversalWorldSync.IsUnlocked((byte)(_state.Floor + 1), _state.Unlocks));
                    upReady = true;
                    break;
                case "fc76ec10-a6e2-4465-ade0-642520e84efc":
                    SetLever(lever, _state.Floor > 0);
                    downReady = true;
                    break;
            }
        }
        return upReady && downReady;
    }

    private static void SetLever(Lever lever, bool usable)
    {
        if (LeverAnimator(lever).GetBool("ACTIVE") == !usable && lever.Consumed == !usable)
            return;
        if (usable)
            lever.SetLeverUpInstantly();
        else
            lever.SetLeverDownInstantly();
    }

    private static void SetFloor(byte cabin, byte floor)
    {
        byte order = UniversalWorldSync.ProjectFloor(cabin, floor);
        if (!Positions(_elevator).TryGetValue(order, out var position))
            return;
        Place(position);
        foreach (var nativeFloor in _elevator.Floors)
            if (nativeFloor.Order == order)
                CurrentFloor(_elevator) = nativeFloor;

        for (byte other = 0; UniversalWorldSync.IsFloor(other); other++)
        {
            string flag = UniversalWorldSync.FloorFlag(other);
            bool set = other == floor;
            if (Core.Events.GetFlag(flag) != set)
                Core.Events.SetFlag(flag, set, false);
        }
    }

    private static void Place(Vector2 point)
    {
        var current = _elevator.transform.position;
        if ((Vector2)current == point)
            return;
        _elevator.transform.position = new Vector3(point.x, point.y, current.z);
        Physics2D.SyncTransforms();
    }

    private static void ReleaseRequest()
    {
        if (_requestPending)
            Core.Input?.SetBlocker(ReservationBlocker, false);
        _requestPending = _requestSent = false;
    }

    private static void ReleaseNativeWait()
    {
        Core.Input?.SetBlocker("elevator_block", false);
        Core.Input?.SetBlocker("bell_block", false);
        _releaseRejectedInput = false;
    }
}
