using System;
using System.Collections.Generic;
using Blasphemous.ModdingAPI;
using Framework.Managers;
using HarmonyLib;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using Tools.Level.Actionables;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Blasphemous.Multiplayer.Client;

internal static class RoomPassageSync
{
    internal const string BellCarrierFlag = "D03Z01S02_BELLCARRIER";
    internal const string BellCarrierEffect = "coop/bell-carrier-wall";
    private const string SewerElevatorFlag = "D01Z05S02_ELEVATORPATHOPENED";
    private const string BellRoom = "D03Z01S02";
    private const string BellWallId = "090251bb-ddf1-4c4e-a02a-8908b90335df";

    private static readonly AccessTools.FieldRef<HiddenArea, bool> HiddenAreaUsed =
        AccessTools.FieldRefAccess<HiddenArea, bool>("triggered");

    private sealed class Passage
    {
        internal readonly string Room, Flag, Object, Machine, OpenState;

        internal Passage(string room, string flag, string objectName, string machine, string openState)
        {
            Room = room;
            Flag = flag;
            Object = objectName;
            Machine = machine;
            OpenState = openState;
        }
    }

    private static readonly Passage[] Passages =
    {
        // These FSMs normally read their flag once on level entry. A teammate
        // can open the other side after that check. Select only the final state.
        new("D17Z01S05", "D17Z01S04_SHORTCUT", "GateShortcutControl", "GateShortcut", "Open Gate"),
        new("D01Z02S06", "D01Z02S07_TELEPORT_ALBERO", "GateControl", "GateControl", "Open gate"),
        new("D01Z02S02", "D01Z02S02_SECRETWALL", "WallControl", "GateControl", "Open gate"),
        new("D01Z02S04", "D01Z02S02_SECRETWALL", "WallControl", "GateControl", "Open gate"),
        new("D01Z04S09", "D01Z05S12_SHORTCUTGATESEWERS", "GateControl", "SewerGateControl", "Switch gates"),
        new("D01Z05S02", SewerElevatorFlag, "ElevatorPathOpened", "Checks if elevator path has been opened", "Open path to elevator"),
        new("D02Z03S02", "D02Z03S02_ARCHDEACONROOM", "GateControl", "Gate Control", "Open ladder"),
        new("D02Z03S11", "D02Z03S02_ARCHDEACONROOM", "ACT_Lever_Golden", "Lever logic", "Change layer in GEO_BLOCKLADDER"),
        new("D04Z02S04", "D04Z02S06_LADDERUNFOLDED", "GateControl", "Ladder Control", "Open ladder"),
        new("D04Z02S06", "D06Z01S23_LADDERUNFOLDED", "GateControl", "Ladder Control", "Open ladder"),
        new("D05Z02S06", "D05Z02S06_GATESTATE", "GateControl", "Gate Control", "Open gate"),
        new("D20Z01S04", "D01Z05S24_SHORTCUTGATESEWERS", "GateControl", "SewerGateControl", "Switch gates"),
        new("D20Z01S06", "D20Z01S06_ECHOESGATE", "GateControl", "SewerGateControl", "Switch gates"),
        new("D20Z01S07", "D20Z01S06_ECHOESGATE", "GateControl", "SewerGateControl", "Switch gates"),
        new("D17Z01S04", "D17Z01S04_WALLDESTROYED", "HiddenWall", "Wall visibility", "Hide Wall forever"),
        new("D09Z01S08", "D09Z01S08_WALLDESTROYED", "WallPathState", "WallPathState", "Open gate and activate grab"),
        new("D20Z01S11", "D20Z01S11_PERPETVAWALL", "WallControl", "GateControl", "Open gate"),
        new("D20Z01S13", "D20Z01S11_PERPETVAWALL", "WallControl", "GateControl", "Open gate"),
        new("D08Z01S02", "D08Z01S02_FACE_BROKEN", "Switch", "State 1", "Change animator to broken"),
        new("D08Z02S03", "D08Z01S02_FACE_BROKEN", "WallController", "Empty", "Disable block"),
    };

    private static readonly HashSet<string> Applied = new();
    private static object _level;
    private static float _nextCheck;

    private static bool CanApply =>
        Main.Multiplayer?.NetworkManager.IsConnected == true && Main.Multiplayer.config.syncSettings.worldState &&
        Main.Multiplayer.CurrentlyInLevel && Core.LevelManager?.InsideChangeLevel == false &&
        !Main.Multiplayer.SpectatorCameraManager.IsViewingOtherRoom;

    internal static void ClearRoom()
    {
        _level = null;
        Applied.Clear();
        _nextCheck = 0f;
    }

    internal static void Update()
    {
        var level = Core.LevelManager?.currentLevel;
        if (!ReferenceEquals(_level, level))
        {
            _level = level;
            Applied.Clear();
            _nextCheck = 0f;
        }
        if (level == null || !CanApply || Time.unscaledTime < _nextCheck)
            return;
        _nextCheck = Time.unscaledTime + 0.25f;

        string room = level.LevelName;
        if (room == BellRoom && !Applied.Contains(BellCarrierFlag) && Core.Events.GetFlag(BellCarrierFlag))
        {
            var area = FindBellWall();
            if (area != null)
            {
                if (!HiddenAreaUsed(area))
                    area.PreviouslyUsed();
                if (HiddenAreaUsed(area))
                    Record(BellCarrierFlag, room);
            }
        }

        foreach (var passage in Passages)
        {
            if (room != passage.Room || Applied.Contains(passage.Flag) || !Core.Events.GetFlag(passage.Flag))
                continue;
            var machine = FindMachine(room, passage.Object, passage.Machine);
            var openState = machine?.Fsm.GetState(passage.OpenState);
            if (openState == null)
                continue;
            if (room == "D08Z01S02" && machine.Fsm.ActiveStateName == "Wait for animation end")
                continue;
            if (machine.Fsm.ActiveStateName != passage.OpenState)
                machine.Fsm.SetState(passage.OpenState);
            if (passage.Flag == SewerElevatorFlag)
            {
                if (!ApplySewerElevatorPassage(machine))
                    continue;
            }
            else if (!ApplyPhysicalActions(machine, openState))
                continue;
            Record(passage.Flag, room);
        }
    }

    // Read targets and values from the native final state. Only enforce physical
    // actions, without replaying animation, flag, audio or interaction actions.
    private static bool ApplyPhysicalActions(PlayMakerFSM machine, FsmState state)
    {
        foreach (var action in state.Actions)
        {
            if (!action.Enabled)
                continue;

            switch (action)
            {
                case ActivateGameObject activate:
                {
                    var target = PhysicalTarget(machine, activate.gameObject);
                    if (target == null)
                        return false;
                    if (activate.recursive.Value)
                    {
                        if (Array.Exists(target.GetComponentsInChildren<Transform>(true),
                            node => node.gameObject.activeSelf != activate.activate.Value))
                            activate.SetActiveRecursively(target, activate.activate.Value);
                    }
                    else if (target.activeSelf != activate.activate.Value)
                        target.SetActive(activate.activate.Value);
                    break;
                }
                case SetLayer layer:
                {
                    var target = PhysicalTarget(machine, layer.gameObject);
                    if (target == null)
                        return false;
                    if (target.layer != layer.layer)
                        target.layer = layer.layer;
                    break;
                }
                case SetPosition position:
                {
                    var target = PhysicalTarget(machine, position.gameObject);
                    if (target == null)
                        return false;
                    bool world = position.space == Space.World;
                    var current = world ? target.transform.position : target.transform.localPosition;
                    var destination = position.vector.IsNone ? current : position.vector.Value;
                    if (!position.x.IsNone) destination.x = position.x.Value;
                    if (!position.y.IsNone) destination.y = position.y.Value;
                    if (!position.z.IsNone) destination.z = position.z.Value;
                    if (current != destination)
                    {
                        if (world)
                            target.transform.position = destination;
                        else
                            target.transform.localPosition = destination;
                    }
                    break;
                }
            }
        }
        return true;
    }

    private static GameObject PhysicalTarget(PlayMakerFSM machine, FsmOwnerDefault reference)
    {
        var target = machine.Fsm.GetOwnerDefaultTarget(reference);
        return target != null && target.scene == machine.gameObject.scene ? target : null;
    }

    // This FSM switches two groups of scene objects on level entry. When the
    // flag arrives later, verify both groups instead of trusting the state name.
    private static bool ApplySewerElevatorPassage(PlayMakerFSM machine)
    {
        GameObject openElements = null;
        GameObject closedElements = null;
        foreach (var root in machine.gameObject.scene.GetRootGameObjects())
        {
            foreach (var node in root.GetComponentsInChildren<Transform>(true))
            {
                if (node.name == "UnveiledElevatorPathElements")
                    openElements = node.gameObject;
                else if (node.name == "HiddenElevatorPathElements")
                    closedElements = node.gameObject;
            }
            if (openElements != null && closedElements != null)
                break;
        }

        if (openElements == null || closedElements == null)
            return false;
        if (closedElements.activeSelf)
            closedElements.SetActive(false);
        if (!openElements.activeSelf)
            openElements.SetActive(true);
        return openElements.activeInHierarchy && !closedElements.activeInHierarchy;
    }

    internal static void ReceiveBellCarrierBreak(string playerName)
    {
        if (!CanApply || Core.LevelManager.currentLevel?.LevelName != BellRoom || Applied.Contains(BellCarrierFlag) ||
            Core.Events.GetFlag(BellCarrierFlag))
            return;
        var sender = Main.Multiplayer.OtherPlayerManager.FindConnectedPlayer(playerName);
        if (sender == null || sender.Team != Main.Multiplayer.PlayerTeam || sender.CurrentScene != BellRoom ||
            sender.IsWatchingOtherRoom)
            return;

        var area = FindBellWall();
        var machine = FindMachine(BellRoom, "BellCarrierAppearance", "BellCarrierScript");
        if (area == null || HiddenAreaUsed(area) || machine == null || machine.Fsm.GetState("Destroy Wall") == null)
            return;

        var progress = Main.Multiplayer.ProgressManager;
        bool previous = progress.BeginRemoteAction();
        try
        {
            machine.Fsm.SetState("Destroy Wall");
        }
        finally
        {
            progress.EndRemoteAction(previous);
        }
    }

    private static HiddenArea FindBellWall()
    {
        foreach (var area in Object.FindObjectsOfType<HiddenArea>())
            if (BreakableSyncManager.IsRoomLayer(BellRoom, area.gameObject.scene.name) && area.GetPersistenID() == BellWallId)
                return area;
        return null;
    }

    private static PlayMakerFSM FindMachine(string room, string objectName, string name)
    {
        foreach (var machine in Object.FindObjectsOfType<PlayMakerFSM>())
            if (machine.gameObject.name == objectName && machine.FsmName == name && machine.Fsm != null &&
                BreakableSyncManager.IsRoomLayer(room, machine.gameObject.scene.name))
                return machine;
        return null;
    }

    private static void Record(string flag, string room)
    {
        Applied.Add(flag);
        ModLog.Info($"[CoopPassage] Restored {flag} in {room}");
    }
}
