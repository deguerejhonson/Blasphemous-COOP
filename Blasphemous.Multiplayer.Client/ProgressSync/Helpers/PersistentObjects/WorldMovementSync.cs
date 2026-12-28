using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Common;
using DG.Tweening;
using Framework.Managers;
using Gameplay.GameControllers.Environment.MovingPlatforms;
using Gameplay.GameControllers.Entities;
using HarmonyLib;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using Tools.Level.Actionables;
using Tools.Level.Interactables;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;
using Penitent = Gameplay.GameControllers.Penitent.Penitent;

namespace Blasphemous.Multiplayer.Client.ProgressSync.Helpers.PersistentObjects;

internal static class WorldMovementSync
{
    internal const string Prefix = ElevatorState.MotionPrefix;
    private const string InAlberoFlag = "D01Z02S03_ELEVATOR_IN_ALBERO";
    private const string UpperCabinAtBottomFlag = "D02Z05S01_ELEVATOR2_ON_BOTTOM";
    private const string UpperOuterCabinAtBottomFlag = "D02Z05S01_ELEVATOR1_ON_BOTTOM";
    private const string UpperOuterCabinEnabledFlag = "D02Z05S01_ELEVATOR1_ENABLED";
    private const string UpperShaftExit = "115c7e6d-c626-4a94-9a86-589258157f57";
    private const string LowerShaftExit = "3af89e03-6fc6-4f33-a20f-46752c34656f";
    private const byte UpperOuterCabin = 1;
    // The upper cabin's native destination is the lower stop in the central room.
    private const byte UpperOuterCentralFloor = 1;
    private const float PassengerDeckInset = 0.45f;
    private const float MaxCabinSpeed = 10000f;
    private static readonly AccessTools.FieldRef<ElusivePlatform, bool> Transitioning =
        AccessTools.FieldRefAccess<ElusivePlatform, bool>("_isTransitioning");
    private static readonly AccessTools.FieldRef<ElusivePlatform, Collider2D> PlatformCollider =
        AccessTools.FieldRefAccess<ElusivePlatform, Collider2D>("_collider");
    private static readonly System.Reflection.MethodInfo Collapse =
        AccessTools.Method(typeof(ElusivePlatform), "DisappearDeco");
    private static readonly System.Reflection.MethodInfo CollapseLayout =
        AccessTools.Method(typeof(ElusivePlatform), "DisappearLayout");
    private static readonly System.Reflection.MethodInfo SetMotionFlags =
        AccessTools.DeclaredMethod(typeof(StraightMovingPlatform), "SetMotionFlags");
    private static readonly AccessTools.FieldRef<StraightMovingPlatform, Vector3> Origin =
        AccessTools.FieldRefAccess<StraightMovingPlatform, Vector3>("_origin");
    private static readonly AccessTools.FieldRef<StraightMovingPlatform, Vector3> Destination =
        AccessTools.FieldRefAccess<StraightMovingPlatform, Vector3>("_destination");
    private static readonly AccessTools.FieldRef<StraightMovingPlatform, string> DestinationFlag =
        AccessTools.FieldRefAccess<StraightMovingPlatform, string>("OnDestination");
    private static readonly AccessTools.FieldRef<StraightMovingPlatform, bool> Running =
        AccessTools.FieldRefAccess<StraightMovingPlatform, bool>("_running");
    private static readonly AccessTools.FieldRef<StraightMovingPlatform, int> JourneyCount =
        AccessTools.FieldRefAccess<StraightMovingPlatform, int>("_journeyCount");
    private static readonly AccessTools.FieldRef<StraightMovingPlatform, Vector2> StartFloor =
        AccessTools.FieldRefAccess<StraightMovingPlatform, Vector2>("OriginPosition");
    private static readonly AccessTools.FieldRef<StraightMovingPlatform, Vector2> EndFloor =
        AccessTools.FieldRefAccess<StraightMovingPlatform, Vector2>("DestinationPosition");
    private static readonly AccessTools.FieldRef<StraightMovingPlatform, Collider2D> CabinCollider =
        AccessTools.FieldRefAccess<StraightMovingPlatform, Collider2D>("_platformCollider");
    private static readonly AccessTools.FieldRef<Lever, Animator> LeverAnimator =
        AccessTools.FieldRefAccess<Lever, Animator>("interactableAnimator");
    private static readonly AccessTools.FieldRef<Lever, bool> LeverConsumed =
        AccessTools.FieldRefAccess<Lever, bool>("consumed");
    private static readonly AccessTools.FieldRef<Lever, bool> LeverBlocked =
        AccessTools.FieldRefAccess<Lever, bool>("IsBlocked");
    private static readonly AccessTools.FieldRef<Lever, bool> LeverLocked =
        AccessTools.FieldRefAccess<Lever, bool>("blocked");
    private static readonly AccessTools.FieldRef<Gate, bool> GateOpen =
        AccessTools.FieldRefAccess<Gate, bool>("open");
    private static readonly AccessTools.FieldRef<Gate, Animator> GateAnimator =
        AccessTools.FieldRefAccess<Gate, Animator>("animator");
    private static readonly System.Reflection.MethodInfo SetGateOpen =
        AccessTools.DeclaredMethod(typeof(Gate), "Open", new[] { typeof(bool), typeof(bool), typeof(bool) });
    private static readonly System.Reflection.MethodInfo EnterDoor = AccessTools.Method(typeof(Door), "EnterDoor");
    private static readonly AccessTools.FieldRef<Door, bool> DoorInUse =
        AccessTools.FieldRefAccess<Door, bool>("passingThrougDoor");
    private const byte InstantState = 0x80;
    private const string PassengerInputBlocker = "COOP_ELEVATOR_PASSENGER";
    private const string TransferInputBlocker = "COOP_ELEVATOR_TRANSFER";
    private sealed class CabinTrip
    {
        internal byte Source;
        internal Guid Id;
        internal string Pilot;
        internal float Deadline;
        internal bool ReachedExit;
        internal string ExitDoorId;
        internal string ExitSpawnId;
        internal bool LeverCall;
        internal byte? ArrivalFloor;
        internal bool SourceReady;
        internal Vector3? ArrivalPosition;
        internal StraightMovingPlatform ArrivalCabin;
        internal Vector2? ArrivalDeckPoint;
    }
    private sealed class PendingLeverAnimation
    {
        internal string Room;
        internal float ExpiresAt;
    }
    private readonly struct CabinJourney
    {
        internal readonly Vector3 Destination;
        internal readonly string SpeedTrailer;

        internal CabinJourney(Vector3 destination, string speedTrailer)
        {
            Destination = destination;
            SpeedTrailer = speedTrailer;
        }
    }
    private static CabinTrip _pilotTrip, _callingTrip, _sourceCall, _incomingTrip, _passengerTrip;
    private static StraightMovingPlatform _incomingTripCabin;
    private static InputManager _transferInput;
    private static float _passengerOffset;
    private static Penitent _passenger;
    private static StraightMovingPlatform _passengerCabin;
    private static Transform _previousPassengerParent;
    private static InputManager _passengerInput;
    private static bool _restorePassengerDamageArea;
    private static ElusivePlatform _receivingCollapse;
    private static readonly HashSet<StraightMovingPlatform> RemoteCabinStarts = new();
    private static readonly HashSet<StraightMovingPlatform> RemoteCabinJourneys = new();
    private static readonly Dictionary<StraightMovingPlatform, float> OriginalCabinSpeeds = new();
    private static readonly Dictionary<StraightMovingPlatform, CabinJourney> LocalCabinJourneys = new();
    private static readonly Dictionary<StraightMovingPlatform, float> AutomaticReturnSuppressions = new();
    private static readonly Dictionary<Lever, byte> KnownLeverStates = new();
    private static readonly HashSet<byte> SeededGates = new();
    private static readonly Dictionary<byte, Lever> RoomLevers = new();
    private static readonly Dictionary<byte, Gate> RoomGates = new();
    private static readonly Dictionary<byte, byte> PendingStates = new();
    private static readonly Dictionary<string, PendingLeverAnimation> PendingLeverAnimations = new();
    private static readonly HashSet<byte> PeerControlSnapshotsSent = new();
    private static bool _peerControlSnapshotPending;
    private static bool _sentInitialCabins;
    private static int _controlLayerCount = -1;
    private static float _suppressLeverUseUntil;
    private static Lever _pendingUpperCallLever;
    private static int _pendingUpperCallFrame;
    private static float _pendingUpperCallDeadline;
    private static StraightMovingPlatform _upperCallJourney;
    private static float _nextCabinSample;
    private static float _nextRiderSample;
    private static bool _sentRider;
    private static byte? _settledShaftDestination;
    private const float AlberoLeverFlagStabilitySeconds = 0.35f;
    private const float PendingLeverAnimationSeconds = 0.75f;
    private static bool _hasAlberoFlagSample;
    private static bool _lastAlberoFlagSample;
    private static float _lastAlberoFlagChange;

    private static string Room => Core.LevelManager?.currentLevel?.LevelName;

    internal static bool UsesCabinSync(Component component, string id) =>
        Main.Multiplayer?.NetworkManager?.IsConnected == true && Main.Multiplayer.SteamSessionManager?.IsInLobby == true &&
        ElevatorState.Find(Room, id) != ElevatorState.Unknown && BreakableSyncManager.IsRoomLayer(Room, component.gameObject.scene.name);

    internal static bool IsSynchronizedShaftLever(Lever lever)
    {
        if (lever == null || Main.Multiplayer?.NetworkManager?.IsConnected != true ||
            Main.Multiplayer.SteamSessionManager?.IsInLobby != true)
            return false;

        string room = Room;
        return ElevatorState.IsShaftLever(ElevatorState.Find(room, lever.GetPersistenID())) &&
            BreakableSyncManager.IsRoomLayer(room, lever.gameObject.scene.name);
    }

    internal static void SendShaftLeverAnimation(Lever lever)
    {
        if (!IsSynchronizedShaftLever(lever))
            return;

        string room = Room;
        string id = lever.GetPersistenID();
        if (string.IsNullOrEmpty(id) || id.Contains("/"))
            return;

        Main.Multiplayer.PlayerAudioSyncManager.Send(Prefix + room + "/lever-animation/" + id + "/246");
        ModLog.Info($"[CoopDiag][Elevator] scene={room} lever=avatar-animation-send id={id}");
    }

    internal static void ClearRoomState()
    {
        ElevatorPassengerCamera.End(arrived: false);
        ReleasePassenger();
        _incomingTrip = null;
        _incomingTripCabin = null;
        _callingTrip = null;
        _sourceCall = null;
        _pendingUpperCallLever = null;
        _upperCallJourney = null;
        if (_transferInput == null)
            _passengerTrip = null;
        RemoteCabinStarts.Clear();
        RemoteCabinJourneys.Clear();
        foreach (var savedSpeed in OriginalCabinSpeeds)
            if (savedSpeed.Key != null)
                savedSpeed.Key.Speed = savedSpeed.Value;
        OriginalCabinSpeeds.Clear();
        LocalCabinJourneys.Clear();
        MultiFloorElevatorSync.ClearRoom();
        AutomaticReturnSuppressions.Clear();
        KnownLeverStates.Clear();
        SeededGates.Clear();
        RoomLevers.Clear();
        RoomGates.Clear();
        _controlLayerCount = -1;
        PendingStates.Clear();
        PendingLeverAnimations.Clear();
        PeerControlSnapshotsSent.Clear();
        _peerControlSnapshotPending = false;
        _hasAlberoFlagSample = false;
        _lastAlberoFlagChange = 0f;
        _sentInitialCabins = false;
        _suppressLeverUseUntil = 0f;
        _nextCabinSample = 0f;
        _nextRiderSample = 0f;
        _sentRider = false;
    }

    internal static void OnRoomUnloading(string source, string destination)
    {
        var trip = _passengerTrip;
        if (_transferInput == null && _passenger != null && !_passenger.Dead && trip != null &&
            ElevatorState.IsInRoom(trip.Source, source) && ElevatorState.IsInRoom(ElevatorState.PairedCabin(trip.Source), destination) &&
            BeginPassengerTransfer())
            ModLog.Info($"[CoopDiag][Elevator] scene={source} passenger=native-room-transfer trip={trip.Id:N} destination={destination}");

        ClearRoomState();
    }

    internal static void OnRoomLoaded(string room)
    {
        // The native level load clears all input blockers before it announces the loaded room.
        if (_transferInput == null || _passengerTrip == null)
            return;
        byte index = ElevatorState.PairedCabin(_passengerTrip.Source);
        if (!ElevatorState.IsInRoom(index, room))
        {
            EndTransfer();
            return;
        }

        _transferInput.SetBlocker(TransferInputBlocker, true);
        HoldPassengerOnArrivalCabin(Core.Logic?.Penitent, index, room);
    }

    internal static void OnPeerEnteredRoom(string enteringPlayer)
    {
        if (Main.Multiplayer?.NetworkManager?.IsConnected != true || !ElevatorState.HasObjects(Room))
            return;

        string localPlayer = Main.Multiplayer.PlayerName;
        string snapshotOwner = localPlayer;
        foreach (var player in Main.Multiplayer.OtherPlayerManager.AllActivePlayers)
            if (player != null && player.PlayerName != enteringPlayer &&
                string.Compare(player.PlayerName, snapshotOwner, StringComparison.Ordinal) < 0)
                snapshotOwner = player.PlayerName;
        if (snapshotOwner != localPlayer)
            return;

        PeerControlSnapshotsSent.Clear();
        _peerControlSnapshotPending = true;
        ModLog.Info($"[CoopDiag][Elevator] scene={Room} peer=control-snapshot-pending joining={enteringPlayer}");
    }

    internal static void ClearTrips()
    {
        _pilotTrip = null;
        _callingTrip = null;
        _sourceCall = null;
        _settledShaftDestination = null;
        EndTransfer();
    }

    internal static bool ProtectsLocalPassenger => _passengerInput != null || _transferInput != null;
    internal static bool IsCarriedPassenger => _passengerInput != null;

    internal static bool ProtectsElevatorRider
    {
        get
        {
            if (ProtectsLocalPassenger || _pilotTrip?.ExitDoorId != null)
                return true;
            var player = Core.Logic?.Penitent;
            var cabin = player?.transform.parent?.GetComponentInParent<StraightMovingPlatform>();
            return cabin != null && UsesCabinSync(cabin, cabin.GetPersistenID()) &&
                Running(cabin) && player.PlatformCharacterController?.isActiveAndEnabled == false;
        }
    }

    internal static bool IsReplicatedCabinMoving(StraightMovingPlatform cabin)
    {
        if (IsPassengerCabin(cabin) || RemoteCabinStarts.Contains(cabin) || RemoteCabinJourneys.Contains(cabin))
            return true;
        string id = cabin.GetPersistenID();
        if (!UsesCabinSync(cabin, id))
            return false;
        byte index = ElevatorState.Find(Room, id);
        byte pair = ElevatorState.PairedCabin(index);
        return pair != ElevatorState.Unknown && (IsPassengerArrival(index) ||
            HasCallForCabin(index) ||
            (Time.realtimeSinceStartup < _suppressLeverUseUntil && !HasNativeRider(cabin)));
    }

    internal static bool ShouldSuppressNativeCabinUse(StraightMovingPlatform cabin)
    {
        if (cabin == null)
            return false;
        if (cabin == _upperCallJourney && Running(cabin))
            return true;

        if (AutomaticReturnSuppressions.TryGetValue(cabin, out float expires))
        {
            AutomaticReturnSuppressions.Remove(cabin);
            if (Time.realtimeSinceStartup <= expires)
            {
                ModLog.Info($"[CoopDiag][Elevator] scene={Room} cabin=automatic-return-blocked " +
                    $"id={cabin.GetPersistenID()}");
                return true;
            }
        }
        return IsReplicatedCabinMoving(cabin);
    }

    private static bool HasCallForCabin(byte index) =>
        _callingTrip?.Source == ElevatorState.PairedCabin(index) || _sourceCall?.Source == index;

    private static bool IsPassengerCabin(StraightMovingPlatform cabin) =>
        _passengerTrip != null && (_passengerCabin == cabin ||
            (_transferInput != null && ElevatorState.Find(Room, cabin.GetPersistenID()) == _passengerTrip.Source));

    private static bool IsPassengerArrival(byte index) =>
        _transferInput != null && _passengerTrip != null &&
        index == ElevatorState.PairedCabin(_passengerTrip.Source);

    internal static bool ManagesArrivalRider =>
        _transferInput != null && _passengerTrip != null &&
        ElevatorState.IsInRoom(ElevatorState.PairedCabin(_passengerTrip.Source), Room);

    private static bool HasNativeRider(StraightMovingPlatform cabin)
    {
        var player = Core.Logic?.Penitent;
        return player != null && player.transform.IsChildOf(cabin.transform) &&
            player.PlatformCharacterController?.isActiveAndEnabled == false;
    }

    internal static bool OnCabinLeverUsed(Lever lever)
    {
        string room = Room;
        string id = lever.GetPersistenID();
        byte leverIndex = ElevatorState.Find(room, id);
        byte index = ElevatorState.ShaftCabinForLever(leverIndex);
        if (index == ElevatorState.Unknown)
            return true;

        ModLog.Info($"[CoopDiag][Elevator] scene={room} lever=requested id={id} " +
            $"consumed={LeverConsumed(lever)} blocked={LeverBlocked(lever)} inAlbero={Core.Events?.GetFlag(InAlberoFlag)} " +
            $"upperAtBottom={Core.Events?.GetFlag(UpperCabinAtBottomFlag)} outerAtBottom={Core.Events?.GetFlag(UpperOuterCabinAtBottomFlag)}");

        // A native lever callback can be raised again while a cross-room call is
        // settling. State replication uses ApplyLeverState and never needs OnUse.
        // Reject that callback before the native pull animation or another request.
        if (LeverConsumed(lever) || LeverBlocked(lever) || _pilotTrip != null || _callingTrip != null ||
            _sourceCall != null || _incomingTrip != null || _passengerTrip != null || _pendingUpperCallLever != null)
        {
            ModLog.Info($"[CoopDiag][Elevator] scene={room} lever=ignored reason=used-or-trip-active " +
                $"id={id}");
            return false;
        }

        var cabin = FindCabin(room, index);
        bool callShaft = cabin != null && !IsReplicatedCabinMoving(cabin) && !Running(cabin) &&
            IsAtFloor(cabin, index, ElevatorState.ConnectionFloor(index), cabin.transform.position);
        bool callUpper = leverIndex == ElevatorState.MountainsCentralCallLever && FindUpperCabinToCall(room) != null;
        if (!callShaft && !callUpper)
        {
            ModLog.Info($"[CoopDiag][Elevator] scene={room} lever=ignored reason=cabin-not-at-connection " +
                $"id={id}");
            return false;
        }

        _suppressLeverUseUntil = Time.realtimeSinceStartup + 2f;
        if (callShaft)
        {
            _callingTrip = new CabinTrip { Source = ElevatorState.PairedCabin(index), Id = Guid.NewGuid(),
                Deadline = Time.realtimeSinceStartup + 35f };
            PendingStates.Remove(index);
            SendCallCommand("cabin-call", _callingTrip.Id);
            ModLog.Info($"[CoopDiag][Elevator] scene={room} lever=waiting trip={_callingTrip.Id:N}");
        }
        if (callUpper)
        {
            _pendingUpperCallLever = lever;
            _pendingUpperCallFrame = Time.frameCount + 1;
            _pendingUpperCallDeadline = Time.realtimeSinceStartup + 5f;
        }
        ModLog.Info($"[CoopDiag][Elevator] scene={room} lever=targets id={id} shaft={callShaft} upper={callUpper}");
        return true;
    }

    private static StraightMovingPlatform FindUpperCabinToCall(string room)
    {
        if (Core.Events?.GetFlag(UpperOuterCabinEnabledFlag) != true)
            return null;

        var cabin = FindCabin(room, UpperOuterCabin);
        return cabin != null && !Running(cabin) && !IsReplicatedCabinMoving(cabin) &&
            IsAtFloor(cabin, UpperOuterCabin, (byte)(1 - UpperOuterCentralFloor), cabin.transform.position)
            ? cabin : null;
    }

    private static void UpdateUpperCabinCall(string room, float now)
    {
        var lever = _pendingUpperCallLever;
        if (lever == null)
            return;
        if (now >= _pendingUpperCallDeadline)
        {
            _pendingUpperCallLever = null;
            return;
        }
        // Give the original lever and CallElevators FSM a chance to start this cabin.
        if (Time.frameCount < _pendingUpperCallFrame || lever.BeingUsed)
            return;

        _pendingUpperCallLever = null;
        var cabin = FindUpperCabinToCall(room);
        if (cabin == null)
            return;

        _upperCallJourney = cabin;
        PendingStates.Remove(UpperOuterCabin);
        BeginCabinMotion(cabin, UpperOuterCabin, UpperOuterCentralFloor);
        ModLog.Info($"[CoopDiag][Elevator] scene={room} lever=upper-cabin-start " +
            $"id={lever.GetPersistenID()} cabin={cabin.GetPersistenID()}");
    }

    internal static bool PrepareElevatorDoor(Door door)
    {
        var trip = _passengerTrip;
        if (trip == null || !door.autoEnter || !BreakableSyncManager.IsRoomLayer(Room, door.gameObject.scene.name))
            return true;

        // A rider at the connection can overlap an auto-enter door before the cabin moves clear.
        if (ManagesArrivalRider && ElevatorState.IsInRoom(trip.Source, door.targetScene))
            return false;
        if (!IsTripExit(trip, door))
            return true;
        if ((trip.LeverCall && !trip.ReachedExit) || DoorInUse(door))
            return false;

        PrepareArrivalFlags();
        return true;
    }

    private static void PrepareArrivalFlags()
    {
        // Mirror the native flags when the cabin leaves its stop and approaches the door.
        Core.Events?.SetFlag(InAlberoFlag, false, false);
        Core.Events?.SetFlag(UpperCabinAtBottomFlag, true, false);
    }

    internal static void OnElevatorDoorEntered(Door door)
    {
        if (Main.Multiplayer?.SteamSessionManager?.IsInLobby != true || !Main.Multiplayer.NetworkManager.IsConnected ||
            !door.autoEnter || !BreakableSyncManager.IsRoomLayer(Room, door.gameObject.scene.name))
            return;

        string doorId = door.GetPersistenID();
        var trip = _pilotTrip;
        if (IsTripExit(trip, door) && !string.IsNullOrEmpty(doorId) && !string.IsNullOrEmpty(door.targetDoor) &&
            trip.ExitDoorId == null)
        {
            trip.ExitDoorId = doorId;
            Main.Multiplayer.PlayerAudioSyncManager.Send(Prefix + Room + "/cabin-door/" + trip.Id.ToString("N") +
                "/" + doorId + "/" + door.targetDoor);
            ModLog.Info($"[CoopDiag][Elevator] scene={Room} pilot=door-start trip={trip.Id:N} door={doorId}");
        }
        else if (_transferInput == null && IsTripExit(_passengerTrip, door))
        {
            _passengerTrip.ExitDoorId = doorId;
            _passengerTrip.ExitSpawnId = door.targetDoor;
            BeginPassengerTransfer(doorAlreadyEntered: true);
        }
    }

    private static bool IsTripExit(CabinTrip trip, Door door) => trip != null &&
        ElevatorState.IsInRoom(trip.Source, Room) &&
        ElevatorState.IsInRoom(ElevatorState.PairedCabin(trip.Source), door.targetScene) &&
        door.GetPersistenID() == (trip.Source == 0 ? UpperShaftExit : LowerShaftExit);

    internal static void OnLocalCabinUse(StraightMovingPlatform cabin)
    {
        RestoreCabinSpeed(cabin);
        RemoteCabinStarts.Remove(cabin);
        RemoteCabinJourneys.Remove(cabin);
        if (_passengerCabin == cabin && !Running(cabin))
        {
            _passengerTrip = null;
            ReleasePassenger("cancelled");
        }
    }

    internal static void OnNativePassengerState()
    {
        if (_transferInput == null)
            _passengerTrip = null;
        ReleasePassenger("native-state", restorePhysics: false);
    }

    internal static void SendCollapse(ElusivePlatform platform, bool decorative)
    {
        if (platform != _receivingCollapse && Main.Multiplayer?.NetworkManager?.IsConnected == true &&
            !string.IsNullOrEmpty(Room) && BreakableSyncManager.IsRoomLayer(Room, platform.gameObject.scene.name))
            Main.Multiplayer.PlayerAudioSyncManager.Send(Prefix + Room + "/" + (decorative ? "collapse" : "layout") +
                "/" + PlatformKey(platform));
    }

    internal static void OnCabinStarted(StraightMovingPlatform cabin, Vector3 destination)
    {
        if (Main.Multiplayer?.SteamSessionManager?.IsInLobby != true || !Main.Multiplayer.NetworkManager.IsConnected)
            return;

        string room = Room;
        string id = cabin.GetPersistenID();
        byte index = ElevatorState.Find(room, id);
        if (!ElevatorState.IsCabin(index) ||
            !BreakableSyncManager.IsRoomLayer(room, cabin.gameObject.scene.name))
            return;

        bool nativeRider = HasNativeRider(cabin);
        if (!ElevatorState.IsScriptedCabin(index))
            AttachPassenger(cabin);
        if (RemoteCabinStarts.Remove(cabin))
        {
            // The native tween has already read Speed when the loop sound starts.
            RestoreCabinSpeed(cabin);
            RemoteCabinJourneys.Add(cabin);
            if (_incomingTripCabin == cabin)
            {
                if (_passengerCabin == cabin)
                {
                    _passengerTrip = _incomingTrip;
                    _passengerOffset = _passenger.transform.position.x - cabin.transform.position.x;
                }
                _incomingTrip = null;
                _incomingTripCabin = null;
            }
            return;
        }
        if (IsPassengerArrival(index))
            return;

        string tripSuffix = string.Empty;
        byte pair = ElevatorState.PairedCabin(index);
        byte exit = ElevatorState.ConnectionFloor(index);
        bool towardRoomExit = pair != ElevatorState.Unknown && IsAtFloor(cabin, index, exit, destination);
        if (nativeRider && _pilotTrip == null && towardRoomExit)
        {
            _pilotTrip = new CabinTrip { Source = index, Id = Guid.NewGuid(), Deadline = Time.realtimeSinceStartup + 35f };
            tripSuffix = "/" + _pilotTrip.Id.ToString("N");
        }
        string speedTrailer = ElevatorState.NeedsShaftArrivalFix(index) ? string.Empty : CabinSpeedTrailer(cabin.Speed);
        PendingStates.Remove(index);
        byte destinationFloor = IsAtFloor(cabin, index, 1, destination) ? (byte)1 : (byte)0;
        Main.Multiplayer.NetworkManager.SendElevatorState(index, ElevatorUpdate.Departed, destinationFloor);
        LocalCabinJourneys[cabin] = new CabinJourney(destination, speedTrailer);
        Main.Multiplayer.PlayerAudioSyncManager.Send(Prefix + room + "/cabin/" + id + "/" +
            string.Format(CultureInfo.InvariantCulture, "{0:R}/{1:R}/{2:R}", destination.x, destination.y, destination.z) +
            tripSuffix + speedTrailer);
    }

    internal static void SendCabinArrival(StraightMovingPlatform cabin)
    {
        byte index = ElevatorState.Find(Room, cabin.GetPersistenID());
        if (_upperCallJourney == cabin)
            _upperCallJourney = null;
        bool localJourney = LocalCabinJourneys.Remove(cabin);
        bool remoteJourney = RemoteCabinJourneys.Remove(cabin);
        if (ElevatorState.NeedsShaftArrivalFix(index) && (localJourney || remoteJourney))
        {
            // StraightMovingPlatform rearms a two-way platform after SetMotionConstraints.
            // A co-op command represents one leg, so stop its automatic return here.
            JourneyCount(cabin) = 0;
            Running(cabin) = false;
            AutomaticReturnSuppressions[cabin] = Time.realtimeSinceStartup + 2f;
        }
        if (_passengerCabin == cabin)
        {
            if (_passengerTrip == null)
                ReleasePassenger("arrival", arrived: true);
            else
                _passengerTrip.ReachedExit = true;
        }
        bool remote = remoteJourney;
        if (_sourceCall?.Source == index && IsAtFloor(cabin, index, ElevatorState.ConnectionFloor(index), cabin.transform.position))
            ConfirmSourceCall();
        if (_pilotTrip != null && index == ElevatorState.PairedCabin(_pilotTrip.Source) && FinishTrip(cabin, index, _pilotTrip))
        {
            _pilotTrip = null;
            return;
        }
        if (!remote && _callingTrip?.SourceReady == true && index == ElevatorState.PairedCabin(_callingTrip.Source) &&
            FinishTrip(cabin, index, _callingTrip))
        {
            _callingTrip = null;
            return;
        }
        if (!remote && !IsPassengerArrival(index) &&
            Main.Multiplayer?.SteamSessionManager?.IsInLobby == true)
            SendCabinFloor(cabin, ElevatorUpdate.Changed);
    }

    private static bool FinishTrip(StraightMovingPlatform cabin, byte index, CabinTrip trip)
    {
        byte floor = (byte)(1 - ElevatorState.ConnectionFloor(index));
        if (!IsAtFloor(cabin, index, floor, cabin.transform.position))
            return false;
        Main.Multiplayer.NetworkManager.SendElevatorTransfer(trip.Source, floor, trip.Id);
        _settledShaftDestination = index;
        ModLog.Info($"[CoopDiag][Elevator] scene={Room} pilot=arrival trip={trip.Id:N} floor={floor}");
        return true;
    }

    private static Vector2 GetFloor(StraightMovingPlatform cabin, byte index, byte floor)
    {
        Vector2 start = StartFloor(cabin), end = EndFloor(cabin);
        if (ElevatorState.PairedCabin(index) != ElevatorState.Unknown && start.y > end.y)
            return floor == 0 ? end : start;
        return floor == 0 ? start : end;
    }

    private static bool IsAtFloor(StraightMovingPlatform cabin, byte index, byte floor, Vector2 position) =>
        (GetFloor(cabin, index, floor) - position).sqrMagnitude < 0.01f;

    private static void SendCabinFloor(StraightMovingPlatform cabin, ElevatorUpdate update)
    {
        string room = Room;
        byte index = ElevatorState.Find(room, cabin.GetPersistenID());
        if (!ElevatorState.IsCabin(index) || !BreakableSyncManager.IsRoomLayer(room, cabin.gameObject.scene.name))
            return;

        Vector2 position = cabin.transform.position;
        if (IsAtFloor(cabin, index, 1, position))
            Main.Multiplayer.NetworkManager.SendElevatorState(index, update, 1);
        else if (IsAtFloor(cabin, index, 0, position))
            Main.Multiplayer.NetworkManager.SendElevatorState(index, update, 0);
    }

    internal static void ObserveLeverVisual(Lever lever, Animator animator)
    {
        if (animator == null || !animator.isInitialized || Main.Multiplayer?.NetworkManager?.IsConnected != true ||
            Main.Multiplayer.SteamSessionManager?.IsInLobby != true || !Main.Multiplayer.CurrentlyInLevel ||
            Core.LevelManager?.InsideChangeLevel != false || Core.UI?.Fade?.IsActive == true)
            return;

        string room = Room;
        byte index = ElevatorState.Find(room, lever.GetPersistenID());
        if (!ElevatorState.IsLever(index) || ElevatorState.IsRooftopMainLever(index) || PendingStates.ContainsKey(index) ||
            !BreakableSyncManager.IsRoomLayer(room, lever.gameObject.scene.name))
            return;

        byte state = GetLeverState(index, lever, animator);
        bool known = KnownLeverStates.TryGetValue(lever, out byte previous);
        if (index == ElevatorState.AlberoCallLever)
        {
            // The native elevator updates this flag several times while a cross-room trip
            // loads and settles. Do not let those transient values animate the lever.
            var events = Core.Events;
            if (events != null && !HasActiveShaftTrip && !_settledShaftDestination.HasValue)
            {
                bool inAlbero = events.GetFlag(InAlberoFlag);
                float now = Time.realtimeSinceStartup;
                if (!_hasAlberoFlagSample || _lastAlberoFlagSample != inAlbero)
                {
                    _hasAlberoFlagSample = true;
                    _lastAlberoFlagSample = inAlbero;
                    _lastAlberoFlagChange = now;
                    return;
                }

                if (now - _lastAlberoFlagChange < AlberoLeverFlagStabilitySeconds)
                    return;

                byte desired = (byte)((state & 4) | (inAlbero ? 3 : 0));
                if ((!known || desired != state) &&
                    ApplyLeverState(index, lever, animator, (byte)(desired | (known ? 0 : InstantState))))
                    ModLog.Info($"[CoopDiag][Elevator] scene={room} lever=shaft-state available={(desired & 6) == 0}");
            }
            return;
        }
        bool canSeed = Main.Multiplayer.SteamSessionManager.IsHost || ElevatorState.ShaftCabin(room) == ElevatorState.Unknown;
        if (known ? previous != state : canSeed)
        {
            var update = known ? ElevatorUpdate.Changed : ElevatorUpdate.Initial;
            ModLog.Info($"[CoopDiag][Elevator] scene={room} lever=state-send id={lever.GetPersistenID()} " +
                $"update={update} previous={(known ? previous.ToString() : "unknown")} state={state}");
            Main.Multiplayer.NetworkManager.SendElevatorState(index, update, state);
        }
        KnownLeverStates[lever] = state;
    }

    private static byte GetLeverState(byte index, Lever lever, Animator animator)
    {
        byte state = (byte)((animator.GetBool("ACTIVE") ? 1 : 0) |
            (LeverConsumed(lever) ? 2 : 0) | (LeverBlocked(lever) ? 4 : 0));
        if (ElevatorState.SyncLeverAvailability(index))
            state |= (byte)((lever.enabled ? 0 : ElevatorState.LeverInactive) |
                (LeverLocked(lever) ? ElevatorState.LeverLocked : 0));
        return state;
    }

    internal static void ObserveGateChange(Gate gate, bool wasOpen)
    {
        if (wasOpen == GateOpen(gate) || _controlLayerCount < 0 || !UsesCabinSync(gate, gate.GetPersistenID()) ||
            Main.Multiplayer.ProgressManager.CurrentlyUpdatingProgress ||
            Main.Multiplayer.SpectatorCameraManager.IsViewingOtherRoom ||
            !Main.Multiplayer.CurrentlyInLevel || Core.LevelManager?.InsideChangeLevel != false)
            return;

        byte index = ElevatorState.Find(Room, gate.GetPersistenID());
        if (!ElevatorState.IsGate(index) || PendingStates.ContainsKey(index))
            return;

        SeededGates.Add(index);
        Main.Multiplayer.NetworkManager.SendElevatorState(index, ElevatorUpdate.Changed, GateOpen(gate) ? (byte)1 : (byte)0);
        ModLog.Info($"[CoopDiag][Elevator] scene={Room} gate=send id={ElevatorState.Id(index)} open={GateOpen(gate)}");
    }

    private static void FindRoomControls(string room)
    {
        if (_controlLayerCount == SceneManager.sceneCount)
            return;
        _controlLayerCount = SceneManager.sceneCount;
        RoomLevers.Clear();
        RoomGates.Clear();
        for (int i = 0; i < _controlLayerCount; i++)
        {
            var layer = SceneManager.GetSceneAt(i);
            if (!layer.isLoaded || !BreakableSyncManager.IsRoomLayer(room, layer.name))
                continue;
            foreach (var root in layer.GetRootGameObjects())
            {
                foreach (var lever in root.GetComponentsInChildren<Lever>(true))
                {
                    byte index = ElevatorState.Find(room, lever.GetPersistenID());
                    if (ElevatorState.IsLever(index))
                        RoomLevers[index] = lever;
                }
                foreach (var gate in root.GetComponentsInChildren<Gate>(true))
                {
                    byte index = ElevatorState.Find(room, gate.GetPersistenID());
                    if (ElevatorState.IsGate(index))
                        RoomGates[index] = gate;
                }
            }
        }
    }

    private static void ObserveRoomControls()
    {
        if (Main.Multiplayer.SpectatorCameraManager.IsViewingOtherRoom)
            return;

        // The native Update callback skips disabled levers. Read the component even
        // during the part of the journey when the PlayMaker controller disables it.
        if (RemoteCabinStarts.Count == 0 && RemoteCabinJourneys.Count == 0)
            foreach (var control in RoomLevers)
                if (control.Value != null && ElevatorState.SyncLeverAvailability(control.Key))
                    ObserveLeverVisual(control.Value, LeverAnimator(control.Value));

        foreach (var control in RoomGates)
        {
            var gate = control.Value;
            if (gate != null && GateAnimator(gate)?.isInitialized == true &&
                !PendingStates.ContainsKey(control.Key) && SeededGates.Add(control.Key))
                Main.Multiplayer.NetworkManager.SendElevatorState(control.Key, ElevatorUpdate.Initial,
                    GateOpen(gate) ? (byte)1 : (byte)0);
        }
    }

    private static void SendPeerControlSnapshots(string room)
    {
        if (!_peerControlSnapshotPending || Main.Multiplayer.SpectatorCameraManager.IsViewingOtherRoom)
            return;

        bool waitingForControl = false;
        int sent = 0;
        foreach (var control in RoomLevers)
        {
            byte index = control.Key;
            if (index == ElevatorState.AlberoCallLever || PeerControlSnapshotsSent.Contains(index))
                continue;
            var lever = control.Value;
            if (lever == null || !lever.gameObject.activeInHierarchy)
            {
                PeerControlSnapshotsSent.Add(index);
                continue;
            }
            var animator = LeverAnimator(lever);
            if (PendingStates.ContainsKey(index) || animator == null || !animator.isInitialized || animator.layerCount == 0 ||
                animator.IsInTransition(0) || lever.BeingUsed)
            {
                waitingForControl = true;
                continue;
            }

            Main.Multiplayer.NetworkManager.SendElevatorState(index, ElevatorUpdate.Snapshot,
                GetLeverState(index, lever, animator));
            PeerControlSnapshotsSent.Add(index);
            sent++;
        }

        foreach (var control in RoomGates)
        {
            byte index = control.Key;
            if (PeerControlSnapshotsSent.Contains(index))
                continue;
            var gate = control.Value;
            if (gate == null || !gate.gameObject.activeInHierarchy)
            {
                PeerControlSnapshotsSent.Add(index);
                continue;
            }
            var animator = GateAnimator(gate);
            if (PendingStates.ContainsKey(index) || animator == null || !animator.isInitialized || animator.layerCount == 0 ||
                animator.IsInTransition(0))
            {
                waitingForControl = true;
                continue;
            }

            Main.Multiplayer.NetworkManager.SendElevatorState(index, ElevatorUpdate.Snapshot,
                GateOpen(gate) ? (byte)1 : (byte)0);
            PeerControlSnapshotsSent.Add(index);
            sent++;
        }

        if (sent != 0)
            ModLog.Info($"[CoopDiag][Elevator] scene={room} peer=control-snapshot-send count={sent}");
        if (!waitingForControl)
        {
            _peerControlSnapshotPending = false;
            PeerControlSnapshotsSent.Clear();
            ModLog.Info($"[CoopDiag][Elevator] scene={room} peer=control-snapshot-complete");
        }
    }

    internal static void ReceiveElevatorState(byte[] data)
    {
        if (data.Length != 3 || !ElevatorState.IsValidState(data[0], data[2]))
            return;

        var update = (ElevatorUpdate)data[1];
        if (ElevatorState.IsMultiFloor(data[0]))
            return;
        if (update == ElevatorUpdate.ShaftSettled)
        {
            byte pair = ElevatorState.PairedCabin(data[0]);
            if (pair != ElevatorState.Unknown &&
                (ElevatorState.IsInRoom(data[0], Room) || ElevatorState.IsInRoom(pair, Room)))
                _settledShaftDestination = data[0];
            if (IsPassengerArrival(data[0]))
                _passengerTrip.ArrivalFloor = (byte)(1 - ElevatorState.ConnectionFloor(data[0]));
            return;
        }
        if (data[0] == ElevatorState.AlberoCallLever || !ElevatorState.IsInRoom(data[0], Room))
            return;
        if (update == ElevatorUpdate.Departed)
            PendingStates.Remove(data[0]);
        else if (update == ElevatorUpdate.Changed || update == ElevatorUpdate.Snapshot)
        {
            PendingStates[data[0]] = (byte)(data[2] | (update == ElevatorUpdate.Snapshot ? InstantState : 0));
            ModLog.Info($"[CoopDiag][Elevator] scene={Room} world-state=receive id={ElevatorState.Id(data[0])} " +
                $"update={update} state={data[2]}");
        }
    }

    internal static void UpdateRoomState()
    {
        float now = Time.realtimeSinceStartup;
        FlushPendingLeverAnimations(Room, now);
        if (_pilotTrip != null && now >= _pilotTrip.Deadline)
            _pilotTrip = null;
        if (_callingTrip != null && now >= _callingTrip.Deadline)
        {
            SendCallCommand("cabin-call-cancel", _callingTrip.Id);
            _callingTrip = null;
        }
        if (_sourceCall != null && now >= _sourceCall.Deadline)
            _sourceCall = null;
        if (_passengerTrip != null && now >= _passengerTrip.Deadline)
        {
            ModLog.Warn($"[CoopDiag][Elevator] scene={Room} passenger=transfer-timeout trip={_passengerTrip.Id:N}");
            EndTransfer();
            ReleasePassenger("transfer-timeout");
        }
        if (_passengerInput != null && (_passenger == null || _passengerCabin == null ||
            !_passengerCabin.isActiveAndEnabled || (_passengerTrip == null && !Running(_passengerCabin)) ||
            _passenger.Dead || _passenger.transform.parent != _passengerCabin.transform))
        {
            // A native setup action can move the rider while the new room initializes.
            if (_transferInput == null || Core.Logic?.Penitent?.Dead == true)
                EndTransfer();
            ReleasePassenger("interrupted");
        }

        string room = Room;
        if (!ElevatorState.HasObjects(room) || !Main.Multiplayer.NetworkManager.IsConnected ||
            !Main.Multiplayer.CurrentlyInLevel || Core.LevelManager?.InsideChangeLevel != false)
            return;

        if (Core.UI?.Fade?.IsActive == true)
        {
            if (_transferInput != null)
                UpdatePassengerTransfer();
            return;
        }

        SendCabinMotionSamples(room, now);
        SendCabinRider(room, now);
        UpdateCabinCalls(room);
        MultiFloorElevatorSync.Update(room, now);
        FindRoomControls(room);

        if (PendingStates.Count > 0)
        {
            var indices = new List<byte>(PendingStates.Keys);
            foreach (byte index in indices)
            {
                if (ElevatorState.IsCabin(index) && !IsPassengerArrival(index) && !HasCallForCabin(index) &&
                    ApplyCabinFloor(room, ElevatorState.Id(index), (PendingStates[index] & 1) != 0) != null)
                    PendingStates.Remove(index);
            }
            foreach (byte index in indices)
                if (ElevatorState.IsControl(index) && ApplyControlState(index, PendingStates[index]))
                    PendingStates.Remove(index);
        }
        ObserveRoomControls();
        SendPeerControlSnapshots(room);

        UpdateUpperCabinCall(room, now);
        UpdatePassengerTransfer();
        if (_settledShaftDestination.HasValue && _passengerTrip == null && _incomingTrip == null &&
            _pilotTrip == null && _callingTrip == null && _sourceCall == null)
        {
            ApplySettledShaftFlags(_settledShaftDestination.Value);
            _settledShaftDestination = null;
        }
        if (_sentInitialCabins || (!Main.Multiplayer.SteamSessionManager.IsHost &&
            ElevatorState.ShaftCabin(room) != ElevatorState.Unknown))
            return;
        _sentInitialCabins = true;
        foreach (var cabin in Object.FindObjectsOfType<StraightMovingPlatform>())
            if (cabin.isActiveAndEnabled && CabinCollider(cabin) != null && !Running(cabin))
                SendCabinFloor(cabin, ElevatorUpdate.Initial);
    }

    private static void SendCabinMotionSamples(string room, float now)
    {
        if (LocalCabinJourneys.Count == 0 || now < _nextCabinSample)
            return;

        _nextCabinSample = now + 0.12f;
        foreach (var entry in LocalCabinJourneys)
        {
            var cabin = entry.Key;
            if (cabin == null || !Running(cabin))
                continue;
            Vector3 target = entry.Value.Destination;
            Vector3 current = cabin.transform.position;
            Main.Multiplayer.NetworkManager.SendPlayerAudio(Prefix + room + "/cabin-motion/" + cabin.GetPersistenID() +
                string.Format(CultureInfo.InvariantCulture, "/{0:R}/{1:R}/{2:R}/{3:R}/{4:R}/{5:R}",
                    target.x, target.y, target.z, current.x, current.y, current.z) + entry.Value.SpeedTrailer);
        }
    }

    private static string CabinSpeedTrailer(float speed) =>
        speed > 0f && speed <= MaxCabinSpeed ? "/" + speed.ToString("R", CultureInfo.InvariantCulture) : string.Empty;

    private static float? ReadCabinSpeed(string room, string id, string value) =>
        !ElevatorState.NeedsShaftArrivalFix(ElevatorState.Find(room, id)) &&
            Players.InteractableSoundSync.TryNumber(value, out float speed) && speed > 0f && speed <= MaxCabinSpeed
            ? speed : (float?)null;

    private static void RestoreCabinSpeed(StraightMovingPlatform cabin)
    {
        if (OriginalCabinSpeeds.TryGetValue(cabin, out float speed))
        {
            cabin.Speed = speed;
            OriginalCabinSpeeds.Remove(cabin);
        }
    }

    private static void SendCabinRider(string room, float now)
    {
        var player = Core.Logic?.Penitent;
        var cabin = _passengerCabin ?? player?.transform.parent?.GetComponentInParent<StraightMovingPlatform>();
        if (player == null || player.Dead || cabin == null || !Running(cabin) ||
            !UsesCabinSync(cabin, cabin.GetPersistenID()) || !HasNativeRider(cabin))
        {
            if (_sentRider)
                Main.Multiplayer.NetworkManager.SendPlayerAudio(Prefix + room + "/cabin-rider");
            _sentRider = false;
            _nextRiderSample = 0f;
            return;
        }
        if (now < _nextRiderSample)
            return;

        _sentRider = true;
        _nextRiderSample = now + 0.25f;
        Vector3 offset = player.transform.position - cabin.transform.position;
        Main.Multiplayer.NetworkManager.SendPlayerAudio(Prefix + room + "/cabin-rider/" + cabin.GetPersistenID() +
            string.Format(CultureInfo.InvariantCulture, "/{0:R}/{1:R}", offset.x, offset.y));
    }

    internal static void Receive(string playerName, string message)
    {
        if (Main.Multiplayer?.NetworkManager?.IsConnected != true)
            return;
        string[] parts = message.Substring(Prefix.Length).Split('/');
        string room = Room;
        if (parts.Length == 3 && parts[1].StartsWith("cabin-call", StringComparison.Ordinal) &&
            ElevatorState.TryReadTripId(parts[2], out Guid call))
        {
            ReceiveCabinCall(parts[0], room, playerName, parts[1], call);
            return;
        }
        if (parts.Length < 2 || room != parts[0])
            return;
        if (parts.Length == 4 && parts[1] == "lever-animation" && parts[3] == "246" &&
            ElevatorState.IsShaftLever(ElevatorState.Find(room, parts[2])) &&
            Main.Multiplayer.CurrentlyInLevel && Core.LevelManager?.InsideChangeLevel == false &&
            Core.UI?.Fade?.IsActive != true)
        {
            if (TryApplyLeverAnimation(playerName))
                ModLog.Info($"[CoopDiag][Elevator] scene={room} lever=avatar-animation-receive id={parts[2]} player={playerName}");
            else
            {
                PendingLeverAnimations[playerName] = new PendingLeverAnimation
                {
                    Room = room,
                    ExpiresAt = Time.realtimeSinceStartup + PendingLeverAnimationSeconds
                };
                ModLog.Info($"[CoopDiag][Elevator] scene={room} lever=avatar-animation-queued id={parts[2]} player={playerName}");
            }
        }
        else if (parts[1] == "cabin-rider")
        {
            var player = Main.Multiplayer.OtherPlayerManager.FindActivePlayer(playerName);
            if (player == null)
                return;
            if (parts.Length == 2)
                player.SetElevatorRider(null, Vector2.zero);
            else if (parts.Length == 5 && ElevatorState.IsCabin(ElevatorState.Find(room, parts[2])) &&
                Players.InteractableSoundSync.TryNumber(parts[3], out float offsetX) && Mathf.Abs(offsetX) <= 8f &&
                Players.InteractableSoundSync.TryNumber(parts[4], out float offsetY) && Mathf.Abs(offsetY) <= 4f)
                player.SetElevatorRider(FindCabin(room, ElevatorState.Find(room, parts[2]))?.transform, new Vector2(offsetX, offsetY));
        }
        else if (parts.Length == 3 && (parts[1] == "collapse" || parts[1] == "layout"))
            ReceiveCollapse(parts[2], parts[1] == "collapse");
        else if (parts.Length == 4 && (parts[1] == "faith" || parts[1] == "ash") &&
            (parts[3] == "0" || parts[3] == "1"))
            PlatformVisibilitySync.Receive(room, parts[1], parts[2], parts[3] == "1");
        else if (parts.Length == 5 && parts[1] == "cabin-door" && parts[3].Length > 0 && parts[4].Length > 0)
        {
            var trip = _passengerTrip ?? _incomingTrip;
            if (trip != null && trip.Pilot == playerName && trip.Id.ToString("N") == parts[2])
            {
                trip.ExitDoorId = parts[3];
                trip.ExitSpawnId = parts[4];
            }
        }
        else if ((parts.Length == 6 || parts.Length == 7) && parts[1] == "cabin" && ElevatorState.IsCabin(ElevatorState.Find(room, parts[2])) &&
            Players.InteractableSoundSync.TryNumber(parts[3], out float x) &&
            Players.InteractableSoundSync.TryNumber(parts[4], out float y) &&
            Players.InteractableSoundSync.TryNumber(parts[5], out float z))
        {
            string trailer = parts.Length == 7 ? parts[6] : null;
            ReceiveCabinStart(room, parts[2], new Vector3(x, y, z), playerName, trailer,
                speed: ReadCabinSpeed(room, parts[2], trailer));
        }
        else if ((parts.Length == 9 || parts.Length == 10) && parts[1] == "cabin-motion" &&
            ElevatorState.IsCabin(ElevatorState.Find(room, parts[2])) &&
            Players.InteractableSoundSync.TryNumber(parts[3], out float targetX) &&
            Players.InteractableSoundSync.TryNumber(parts[4], out float targetY) &&
            Players.InteractableSoundSync.TryNumber(parts[5], out float targetZ) &&
            Players.InteractableSoundSync.TryNumber(parts[6], out float currentX) &&
            Players.InteractableSoundSync.TryNumber(parts[7], out float currentY) &&
            Players.InteractableSoundSync.TryNumber(parts[8], out float currentZ))
            ReceiveCabinStart(room, parts[2], new Vector3(targetX, targetY, targetZ), playerName, null,
                currentPosition: new Vector3(currentX, currentY, currentZ),
                speed: parts.Length == 10 ? ReadCabinSpeed(room, parts[2], parts[9]) : null);
    }

    internal static void ReceiveTransfer(string pilot, byte[] data, int offset)
    {
        byte source = data[offset];
        byte destination = ElevatorState.PairedCabin(source);
        byte floor = data[offset + 1];
        if (destination == ElevatorState.Unknown || floor != 1 - ElevatorState.ConnectionFloor(destination))
            return;
        _settledShaftDestination = destination;

        var trip = _passengerTrip ?? _incomingTrip;
        if (trip == null || trip.Pilot != pilot || trip.Source != source)
            return;
        var token = new byte[16];
        Array.Copy(data, offset + 2, token, 0, token.Length);
        if (new Guid(token) != trip.Id)
            return;

        trip.ArrivalFloor = data[offset + 1];
        trip.Deadline = Time.realtimeSinceStartup + 35f;
        ModLog.Info($"[CoopDiag][Elevator] scene={Room} passenger=pilot-arrived trip={trip.Id:N} floor={trip.ArrivalFloor}");
    }

    private static void ApplySettledShaftFlags(byte destination)
    {
        var events = Core.Events;
        if (events == null)
            return;
        bool inAlbero = destination == 2;
        if (events.GetFlag(UpperCabinAtBottomFlag) != inAlbero)
            events.SetFlag(UpperCabinAtBottomFlag, inAlbero, false);
        if (events.GetFlag(InAlberoFlag) != inAlbero)
            events.SetFlag(InAlberoFlag, inAlbero, false);
    }

    private static void UpdatePassengerTransfer()
    {
        var trip = _passengerTrip;
        if (trip == null)
            return;
        byte index = ElevatorState.PairedCabin(trip.Source);
        string destination = ElevatorState.Room(index);
        if (_transferInput == null)
        {
            if (_passenger == null || _passenger.Dead || !trip.ReachedExit || !ElevatorState.IsInRoom(trip.Source, Room))
                return;

            if (!trip.LeverCall && trip.ExitSpawnId == null && !trip.ArrivalFloor.HasValue)
                return;
            var spawner = Core.SpawnManager;
            if (spawner == null || !BeginPassengerTransfer())
                return;

            var exit = FindPassengerExit(trip);
            if (!TryEnterPassengerExit(exit))
            {
                // ND and SA are the native spawn names of the lower and upper shaft doors.
                string spawn = exit?.targetDoor ?? trip.ExitSpawnId ?? (trip.Source == 0 ? "ND" : "SA");
                PrepareArrivalFlags();
                ModLog.Info($"[CoopDiag][Elevator] scene={Room} passenger=shaft-spawn trip={trip.Id:N} spawn={spawn}");
                spawner.SpawnFromDoor(destination, spawn, true);
            }
            return;
        }
        if (ElevatorState.IsInRoom(trip.Source, Room))
            return;
        if (Room != destination)
        {
            EndTransfer();
            return;
        }

        var player = Core.Logic?.Penitent;
        if (player == null || player.Dead)
            return;

        HoldPassengerOnArrivalCabin(player, index, destination);
        var cabin = _passengerCabin;
        if (cabin == null)
            return;
        if (trip.LeverCall && !trip.SourceReady)
        {
            // A boarded passenger confirms from the destination, after its scene has been announced.
            trip.SourceReady = true;
            SendCallCommand("cabin-call-ready", trip.Id);
        }
        byte landing = (byte)(1 - ElevatorState.ConnectionFloor(index));
        bool moving = DOTween.IsTweening(cabin.transform);
        if (!IsAtFloor(cabin, index, landing, cabin.transform.position))
        {
            if (!moving && !RemoteCabinStarts.Contains(cabin) &&
                (trip.ArrivalFloor.HasValue || trip.ArrivalPosition.HasValue))
            {
                // If the pilot finished during the load, play the native leg from the connection.
                BeginCabinMotion(cabin, index, landing, trip.ArrivalPosition);
                RemoteCabinStarts.Add(cabin);
                ModLog.Info($"[CoopDiag][Elevator] scene={Room} passenger=arrival-motion trip={trip.Id:N}");
            }
            return;
        }
        if (moving)
            return;

        PendingStates.Remove(index);
        ReleasePassenger("destination-ready");
        ModLog.Info($"[CoopDiag][Elevator] scene={Room} passenger=destination-ready trip={trip.Id:N}");
        EndTransfer();
    }

    private static void HoldPassengerOnArrivalCabin(Penitent player, byte index, string room)
    {
        var trip = _passengerTrip;
        var controller = player?.PlatformCharacterController;
        if (trip == null || player == null || player.Dead || player.Physics == null || controller == null)
            return;
        var cabin = _passengerCabin != null ? _passengerCabin : FindCabin(room, index);
        if (cabin == null)
            return;

        if (trip.ArrivalCabin != cabin)
        {
            trip.ArrivalCabin = cabin;
            trip.ArrivalDeckPoint = null;
            byte connection = ElevatorState.ConnectionFloor(index);
            if (!Running(cabin) && !DOTween.IsTweening(cabin.transform) &&
                !IsAtFloor(cabin, index, connection, cabin.transform.position))
                SetCabinFloor(cabin, index, connection);
        }

        if (_passengerInput != null && (_passenger != player || player.transform.parent != cabin.transform))
            ReleasePassenger("arrival-rebind");

        if (trip.ArrivalDeckPoint is Vector2 localFeet)
        {
            if (_passenger == player && player.transform.parent == cabin.transform && !controller.isActiveAndEnabled &&
                ((Vector2)player.transform.localPosition - localFeet).sqrMagnitude < 0.001f)
                return;

            player.Teleport((Vector2)cabin.transform.TransformPoint(localFeet));
        }
        else
        {
            var collider = CabinCollider(cabin);
            if (collider == null || !collider.enabled)
                return;
            var bounds = collider.bounds;
            float inset = Mathf.Min(PassengerDeckInset, bounds.extents.x);
            float x = Mathf.Clamp(cabin.transform.position.x + _passengerOffset, bounds.min.x + inset, bounds.max.x - inset);
            player.Teleport(new Vector2(x, bounds.max.y + 0.02f));
        }

        if (_passengerInput == null)
        {
            AttachPassenger(cabin, arriving: true);
            if (_passengerCabin == cabin)
                trip.ArrivalDeckPoint = player.transform.localPosition;
        }
        else
        {
            player.Physics.EnablePhysics(false);
            controller.IsGrounded = true;
        }
    }

    private static bool HasActiveShaftTrip => _pilotTrip != null || _callingTrip != null ||
        _sourceCall != null || _incomingTrip != null || _passengerTrip != null || _transferInput != null;

    private static bool TryApplyLeverAnimation(string playerName)
    {
        var manager = Main.Multiplayer?.OtherPlayerManager;
        if (manager == null)
            return false;

        foreach (var player in manager.AllActivePlayers)
        {
            if (player == null || player.name != "_" + playerName)
                continue;

            manager.ReceiveAnimation(playerName, 246);
            return true;
        }

        return false;
    }

    private static void FlushPendingLeverAnimations(string room, float now)
    {
        if (PendingLeverAnimations.Count == 0)
            return;

        foreach (string playerName in new List<string>(PendingLeverAnimations.Keys))
        {
            PendingLeverAnimation pending = PendingLeverAnimations[playerName];
            if (pending.Room != room)
            {
                PendingLeverAnimations.Remove(playerName);
                continue;
            }

            if (now >= pending.ExpiresAt)
            {
                PendingLeverAnimations.Remove(playerName);
                ModLog.Info($"[CoopDiag][Elevator] scene={room} lever=avatar-animation-dropped player={playerName} reason=player-not-ready");
                continue;
            }

            if (Core.LevelManager?.InsideChangeLevel != false || Core.UI?.Fade?.IsActive == true)
                continue;

            if (TryApplyLeverAnimation(playerName))
            {
                PendingLeverAnimations.Remove(playerName);
                ModLog.Info($"[CoopDiag][Elevator] scene={room} lever=avatar-animation-receive player={playerName} queued=true");
            }
        }
    }

    private static Door FindPassengerExit(CabinTrip trip)
    {
        foreach (var door in Object.FindObjectsOfType<Door>())
            if (door.autoEnter && IsTripExit(trip, door) && !string.IsNullOrEmpty(door.targetDoor) &&
                BreakableSyncManager.IsRoomLayer(Room, door.gameObject.scene.name))
                return door;
        return null;
    }

    private static bool TryEnterPassengerExit(Door door)
    {
        if (EnterDoor == null || door == null || !door.isActiveAndEnabled)
            return false;
        if (DoorInUse(door))
            return true;

        // Use the door's own fade and spawn so the destination elevator can run its arrival.
        bool oldProgressState = Main.Multiplayer.ProgressManager.BeginRemoteAction();
        try
        {
            EnterDoor.Invoke(door, null);
            return DoorInUse(door) || Core.LevelManager?.InsideChangeLevel == true;
        }
        catch (Exception exception)
        {
            ModLog.Warn($"[CoopDiag][Elevator] Native passenger door failed: {exception.GetBaseException().Message}");
            return false;
        }
        finally
        {
            Main.Multiplayer.ProgressManager.EndRemoteAction(oldProgressState);
        }
    }

    private static bool BeginPassengerTransfer(bool doorAlreadyEntered = false)
    {
        _transferInput = Core.Input;
        if (_transferInput == null)
            return false;
        _transferInput.SetBlocker(TransferInputBlocker, true);
        _passengerTrip.Deadline = Time.realtimeSinceStartup + 35f;
        ModLog.Info($"[CoopDiag][Elevator] scene={Room} passenger=door-start trip={_passengerTrip.Id:N}");
        ReleasePassenger("transfer", restorePhysics: !doorAlreadyEntered);
        return true;
    }

    private static void EndTransfer()
    {
        _transferInput?.SetBlocker(TransferInputBlocker, false);
        _transferInput = null;
        _passengerTrip = null;
    }

    private static bool ApplyControlState(byte index, byte state)
    {
        if (ElevatorState.IsLever(index))
        {
            if (!RoomLevers.TryGetValue(index, out var lever) || lever == null)
                return false;
            if (ElevatorState.SyncLeverAvailability(index) && !lever.enabled &&
                (state & ElevatorState.LeverInactive) == 0 &&
                (RemoteCabinStarts.Count != 0 || RemoteCabinJourneys.Count != 0))
                return false;

            return ApplyLeverState(index, lever, LeverAnimator(lever), state);
        }

        if (!RoomGates.TryGetValue(index, out var gate) || gate == null ||
            GateAnimator(gate)?.isInitialized != true || SetGateOpen == null)
            return false;

        bool open = (state & 1) != 0;
        bool instant = (state & InstantState) != 0;
        if (open)
        {
            byte cabinIndex = ElevatorState.GateCabin(index);
            var cabin = FindCabin(Room, cabinIndex);
            if (PendingStates.ContainsKey(cabinIndex) || (cabin != null && Running(cabin)))
                return false;
        }
        SeededGates.Add(index);
        if (GateOpen(gate) == open)
            return true;

        var progress = Main.Multiplayer.ProgressManager;
        bool wasUpdating = progress.BeginRemoteAction();
        try
        {
            SetGateOpen.Invoke(gate, new object[] { open, !instant, instant });
            ModLog.Info($"[CoopDiag][Elevator] scene={Room} gate=apply id={ElevatorState.Id(index)} open={open} instant={instant}");
        }
        finally
        {
            progress.EndRemoteAction(wasUpdating);
        }
        return true;
    }

    private static bool ApplyLeverState(byte index, Lever lever, Animator animator, byte state)
    {
        if (animator == null || !animator.isInitialized || lever.BeingUsed)
            return false;

        bool active = (state & 1) != 0;
        byte normalizedState = (byte)(state & ~InstantState);
        bool currentActive = animator.GetBool("ACTIVE");
        bool known = KnownLeverStates.TryGetValue(lever, out byte previous);
        if (!known || previous != normalizedState || currentActive != active)
            ModLog.Info($"[CoopDiag][Elevator] scene={Room} lever=state-apply id={lever.GetPersistenID()} " +
                $"previous={(known ? previous.ToString() : "unknown")} active={currentActive} state={normalizedState}");
        // The native Consumed setter raises interaction callbacks.
        LeverConsumed(lever) = (state & 2) != 0;
        LeverBlocked(lever) = (state & 4) != 0;
        if (ElevatorState.SyncLeverAvailability(index))
        {
            LeverLocked(lever) = (state & ElevatorState.LeverLocked) != 0;
            lever.enabled = (state & ElevatorState.LeverInactive) == 0;
        }
        KnownLeverStates[lever] = normalizedState;
        if ((state & InstantState) != 0)
            animator.Play(active ? "Down" : "Up", 0, 1f);
        animator.SetBool("ACTIVE", active);
        return true;
    }

    private static StraightMovingPlatform FindCabin(string room, byte index)
    {
        if (!ElevatorState.IsInRoom(index, room))
            return null;
        string id = ElevatorState.Id(index);
        foreach (var cabin in Object.FindObjectsOfType<StraightMovingPlatform>())
            if (cabin.GetPersistenID() == id && cabin.isActiveAndEnabled && CabinCollider(cabin)?.enabled == true &&
                BreakableSyncManager.IsRoomLayer(room, cabin.gameObject.scene.name))
                return cabin;
        return null;
    }

    private static StraightMovingPlatform ApplyCabinFloor(string room, string id, bool atEnd)
    {
        byte index = ElevatorState.Find(room, id);
        var cabin = FindCabin(room, index);
        if (cabin == null || Running(cabin) || IsPassengerCabin(cabin))
            return null;
        byte floor = atEnd ? (byte)1 : (byte)0;
        if (((Vector2)cabin.transform.position - GetFloor(cabin, index, floor)).sqrMagnitude >= 0.000001f &&
            IsLocalPlayerOnCabin(cabin))
            return null;
        SetCabinFloor(cabin, index, floor);
        return cabin;
    }

    private static void SetCabinFloor(StraightMovingPlatform cabin, byte index, byte atFloor)
    {
        Vector2 floor = GetFloor(cabin, index, atFloor);
        Vector2 otherFloor = GetFloor(cabin, index, (byte)(1 - atFloor));
        var position = cabin.transform.position;
        if (((Vector2)position - floor).sqrMagnitude >= 0.000001f)
        {
            cabin.transform.position = new Vector3(floor.x, floor.y, position.z);
            Physics2D.SyncTransforms();
            ModLog.Info($"[CoopDiag][Elevator] scene={Room} cabin={cabin.name} restoredFloor={floor.ToString("F3")}");
        }
        Origin(cabin) = new Vector3(floor.x, floor.y, position.z);
        Destination(cabin) = new Vector3(otherFloor.x, otherFloor.y, Destination(cabin).z);
        // A restored position skips the native arrival, which normally changes the lever's flag.
        bool nativeDestination = (floor - EndFloor(cabin)).sqrMagnitude < 0.000001f;
        string flag = DestinationFlag(cabin);
        if (!string.IsNullOrEmpty(flag) && Core.Events != null && Core.Events.GetFlag(flag) != nativeDestination)
        {
            SetMotionFlags?.Invoke(cabin, null);
            ModLog.Info($"[CoopDiag][Elevator] scene={Room} cabin={cabin.name} restoredFlag={flag}:{nativeDestination}");
        }
    }

    private static void BeginCabinMotion(StraightMovingPlatform cabin, byte index, byte landing, Vector3? current = null)
    {
        Vector2 start = GetFloor(cabin, index, (byte)(1 - landing));
        Vector2 end = GetFloor(cabin, index, landing);
        Origin(cabin) = new Vector3(start.x, start.y, cabin.transform.position.z);
        Destination(cabin) = new Vector3(end.x, end.y, Destination(cabin).z);
        JourneyCount(cabin) = 0;
        if (current.HasValue && IsOnCabinRoute(cabin, current.Value) && ((Vector2)(current.Value - Destination(cabin))).sqrMagnitude >= 0.01f)
        {
            cabin.transform.position = current.Value;
            Physics2D.SyncTransforms();
        }
        Running(cabin) = true;
    }

    private static void ReceiveCollapse(string key, bool decorative)
    {
        foreach (var platform in Object.FindObjectsOfType<ElusivePlatform>())
        {
            if (!BreakableSyncManager.IsRoomLayer(Room, platform.gameObject.scene.name) || PlatformKey(platform) != key)
                continue;
            var collider = PlatformCollider(platform);
            if (platform.isActiveAndEnabled && collider != null && collider.enabled && !Transitioning(platform))
            {
                _receivingCollapse = platform;
                try
                {
                    Transitioning(platform) = true;
                    platform.StartCoroutine((IEnumerator)(decorative ? Collapse : CollapseLayout).Invoke(platform, null));
                }
                catch
                {
                    Transitioning(platform) = false;
                    throw;
                }
                finally
                {
                    _receivingCollapse = null;
                }
            }
            return;
        }
    }

    private static void SendCallCommand(string command, Guid id) =>
        Main.Multiplayer.NetworkManager.SendPlayerAudio(Prefix + Room + "/" + command + "/" + id.ToString("N"));

    private static void ReceiveCabinCall(string senderRoom, string room, string sender, string command, Guid id)
    {
        byte cabin = ElevatorState.ShaftCabin(room);
        byte pair = ElevatorState.PairedCabin(cabin);
        if (pair == ElevatorState.Unknown)
            return;
        if (command == "cabin-call-cancel")
        {
            if (_callingTrip?.Id == id && senderRoom == room)
                _callingTrip = null;
            if (_sourceCall?.Id == id && ElevatorState.IsInRoom(pair, senderRoom))
                _sourceCall = null;
            if (_passengerTrip?.Id == id && _transferInput == null)
                _passengerTrip = null;
            if (_incomingTrip?.Id == id)
            {
                _incomingTrip = null;
                _incomingTripCabin = null;
            }
            return;
        }
        if (!ElevatorState.IsInRoom(pair, senderRoom))
            return;
        if (command == "cabin-call-ready" && _callingTrip?.Id == id)
            _callingTrip.SourceReady = true;
        else if (command == "cabin-call")
        {
            PendingStates.Remove(cabin);
            _sourceCall = new CabinTrip { Source = cabin, Pilot = sender, Id = id, Deadline = Time.realtimeSinceStartup + 35f };
        }
    }

    private static void ConfirmSourceCall()
    {
        if (_passengerTrip?.Id != _sourceCall.Id)
            SendCallCommand("cabin-call-ready", _sourceCall.Id);
        _sourceCall = null;
    }

    private static void UpdateCabinCalls(string room)
    {
        var trip = _sourceCall ?? _callingTrip;
        if (trip == null)
            return;
        bool sourceLeg = trip == _sourceCall;
        if (!sourceLeg && !trip.SourceReady)
            return;
        byte index = sourceLeg ? trip.Source : ElevatorState.PairedCabin(trip.Source);
        var cabin = FindCabin(room, index);
        if (cabin == null || Running(cabin))
            return;

        byte connection = ElevatorState.ConnectionFloor(index);
        if (sourceLeg)
        {
            if (IsAtFloor(cabin, index, connection, cabin.transform.position))
                ConfirmSourceCall();
            else
            {
                Vector2 exit = GetFloor(cabin, index, connection);
                ReceiveCabinStart(room, ElevatorState.Id(index), new Vector3(exit.x, exit.y, Destination(cabin).z),
                    trip.Pilot, trip.Id.ToString("N"), leverCall: true);
            }
        }
        else if (IsAtFloor(cabin, index, connection, cabin.transform.position))
            BeginCabinMotion(cabin, index, (byte)(1 - connection));
    }

    private static bool IsOnCabinRoute(StraightMovingPlatform cabin, Vector2 point)
    {
        Vector2 origin = Origin(cabin), segment = (Vector2)Destination(cabin) - origin;
        if (segment.sqrMagnitude < 0.01f)
            return false;
        float along = Vector2.Dot(point - origin, segment) / segment.sqrMagnitude;
        return along >= 0f && along <= 1f && (origin + segment * along - point).sqrMagnitude <= 0.01f;
    }

    private static void ReceiveCabinStart(string room, string id, Vector3 target, string pilot, string token,
        bool leverCall = false, Vector3? currentPosition = null, float? speed = null)
    {
        byte index = ElevatorState.Find(room, id);
        var arrival = IsPassengerArrival(index) ? _passengerTrip : null;
        if (arrival != null)
        {
            if (arrival.Pilot != pilot)
                return;
            var cabin = FindCabin(room, index);
            if (cabin != null && IsAtFloor(cabin, index, (byte)(1 - ElevatorState.ConnectionFloor(index)), target))
            {
                Vector2 connection = GetFloor(cabin, index, ElevatorState.ConnectionFloor(index));
                arrival.ArrivalPosition = currentPosition ?? new Vector3(connection.x, connection.y, target.z);
            }
            return;
        }

        foreach (var cabin in Object.FindObjectsOfType<StraightMovingPlatform>())
        {
            if (cabin.GetPersistenID() != id || !BreakableSyncManager.IsRoomLayer(room, cabin.gameObject.scene.name))
                continue;
            if (!cabin.isActiveAndEnabled || Running(cabin) ||
                ((Vector2)((currentPosition ?? cabin.transform.position) - target)).sqrMagnitude < 0.01f)
                return;

            if (currentPosition.HasValue && !IsOnCabinRoute(cabin, currentPosition.Value))
                return;

            if (((Vector2)(Origin(cabin) - target)).sqrMagnitude < 0.01f)
            {
                Vector3 previousDestination = Destination(cabin);
                Destination(cabin) = Origin(cabin);
                Origin(cabin) = previousDestination;
            }
            else if (((Vector2)(Destination(cabin) - target)).sqrMagnitude >= 0.01f)
                return;

            JourneyCount(cabin) = 0;
            if (ElevatorState.TryReadTripId(token, out Guid tripId) && ElevatorState.PairedCabin(index) != ElevatorState.Unknown)
            {
                _incomingTrip = new CabinTrip { Source = index, Id = tripId, Pilot = pilot,
                    Deadline = Time.realtimeSinceStartup + 35f, LeverCall = leverCall };
                _incomingTripCabin = cabin;
            }
            PendingStates.Remove(index);
            RemoteCabinStarts.Add(cabin);
            if (speed.HasValue)
            {
                OriginalCabinSpeeds[cabin] = cabin.Speed;
                cabin.Speed = speed.Value;
            }
            if (!ElevatorState.IsScriptedCabin(index))
                AttachPassenger(cabin);
            if (currentPosition.HasValue)
            {
                cabin.transform.position = currentPosition.Value;
                Physics2D.SyncTransforms();
            }
            Running(cabin) = true;
            return;
        }
    }

    private static void AttachPassenger(StraightMovingPlatform cabin, bool arriving = false)
    {
        var player = Core.Logic?.Penitent;
        var collider = CabinCollider(cabin);
        var controller = player?.PlatformCharacterController;
        var input = Core.Input;
        if (_passengerInput != null || player == null || player.Dead || collider == null || !collider.enabled ||
            player.Physics == null || controller == null || (!arriving && (!controller.isActiveAndEnabled || !controller.IsGrounded)) ||
            input == null)
            return;

        if (!arriving && !IsLocalPlayerOnCabin(cabin))
            return;

        _passenger = player;
        _passengerCabin = cabin;
        var parent = player.transform.parent;
        _previousPassengerParent = arriving && parent != null && parent.GetComponentInParent<StraightMovingPlatform>() != null
            ? null : parent;
        _passengerInput = input;
        player.transform.SetParent(cabin.transform, true);
        player.Physics.EnablePhysics(false);
        // The native animator reads grounding from the controller even while it is disabled.
        controller.IsGrounded = true;
        _restorePassengerDamageArea = player.DamageArea != null && player.DamageArea.enabled;
        if (_restorePassengerDamageArea)
            player.DamageArea.enabled = false;
        input.SetBlocker(PassengerInputBlocker, true);
        ElevatorPassengerCamera.Begin(player, Room, cabin.GetPersistenID());
        ModLog.Info($"[CoopDiag][Elevator] scene={Room} passenger=attached cabin={cabin.name} " +
            $"arriving={arriving} local={player.transform.localPosition.ToString("F3")}");
    }

    private static bool IsLocalPlayerOnCabin(StraightMovingPlatform cabin)
    {
        var player = Core.Logic?.Penitent;
        var collider = CabinCollider(cabin);
        if (player == null || player.Dead || collider == null || !collider.enabled)
            return false;
        Bounds bounds = collider.bounds;
        Vector3 feet = player.transform.position;
        return player.transform.IsChildOf(cabin.transform) ||
            (feet.x >= bounds.min.x && feet.x <= bounds.max.x && Mathf.Abs(feet.y - bounds.max.y) <= 0.35f);
    }

    private static void ReleasePassenger(string reason = "room-ended", bool restorePhysics = true, bool arrived = false)
    {
        var input = _passengerInput;
        if (input == null)
            return;

        ElevatorPassengerCamera.End(arrived);
        try
        {
            if (restorePhysics && _passenger != null && _passengerCabin != null &&
                _passenger.transform.parent == _passengerCabin.transform)
            {
                _passenger.transform.SetParent(_previousPassengerParent, true);
                var controller = _passenger.PlatformCharacterController;
                var motion = controller?.PlatformCharacterPhysics;
                if (motion != null)
                {
                    motion.Acceleration = Vector3.zero;
                    motion.Velocity = Vector3.zero;
                }
                controller?.ResetPreviousPosition();
                _passenger.Physics?.EnablePhysics(true);
            }
        }
        finally
        {
            if (_restorePassengerDamageArea && _passenger != null && _passenger.DamageArea != null && !_passenger.Dead)
                _passenger.DamageArea.enabled = true;
            _restorePassengerDamageArea = false;
            _passenger = null;
            _passengerCabin = null;
            _previousPassengerParent = null;
            _passengerInput = null;
            input.SetBlocker(PassengerInputBlocker, false);
        }
        ModLog.Info($"[CoopDiag][Elevator] scene={Room} passenger=released reason={reason}");
    }

    internal static string PlatformKey(Component platform)
    {
        Vector3 point = platform.transform.position;
        string path = string.Format(CultureInfo.InvariantCulture, "{0}@{1:0.00},{2:0.00},{3:0.00}",
            platform.gameObject.scene.name, point.x, point.y, point.z);
        for (Transform part = platform.transform; part != null; part = part.parent)
            path = part.name.Length.ToString(CultureInfo.InvariantCulture) + ":" + part.name + path;
        uint hash = 2166136261;
        foreach (char value in path)
            hash = unchecked((hash ^ value) * 16777619);
        return hash.ToString("x8", CultureInfo.InvariantCulture);
    }

}

[HarmonyPatch(typeof(global::FreeFallSensor), "KillPlayer")]
internal static class ElevatorPassengerFallPatch
{
    private static bool Prefix() => !WorldMovementSync.ProtectsElevatorRider;
}

[HarmonyPatch(typeof(CheckTrap), "DeathByAbyssTrap")]
internal static class ElevatorPassengerAbyssPatch
{
    private static bool Prefix(CheckTrap __instance) =>
        __instance.EntityOwner != Core.Logic?.Penitent || !WorldMovementSync.ProtectsElevatorRider;
}
