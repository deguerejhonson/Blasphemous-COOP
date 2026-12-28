using System;
using System.Collections.Generic;
using Blasphemous.ModdingAPI;
using Framework.Managers;
using HarmonyLib;
using HutongGames.PlayMaker;
using Tools.Level.Actionables;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Blasphemous.Multiplayer.Client;

internal static class RoomPassageSync
{
    internal const string BellCarrierFlag = "D03Z01S02_BELLCARRIER";
    internal const string BellCarrierEffect = "coop/bell-carrier-wall";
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
                Record(BellCarrierFlag, room);
            }
        }

        foreach (var passage in Passages)
        {
            if (room != passage.Room || Applied.Contains(passage.Flag) || !Core.Events.GetFlag(passage.Flag))
                continue;
            var machine = FindMachine(room, passage.Object, passage.Machine);
            if (machine == null || machine.Fsm.GetState(passage.OpenState) == null)
                continue;
            if (room == "D08Z01S02" && machine.Fsm.ActiveStateName == "Wait for animation end")
                continue;
            if (machine.Fsm.ActiveStateName != passage.OpenState)
                machine.Fsm.SetState(passage.OpenState);
            Record(passage.Flag, room);
        }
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
