using System;
using Framework.Managers;

namespace Blasphemous.Multiplayer.Client.ProgressSync.Helpers;

internal static class StoryNpcProgress
{
    internal const string JibraelAccepted = "SANTOS_AMANECIDA_ACTIVATED";

    internal static void Apply(string flag)
    {
        string room = Core.LevelManager?.currentLevel?.LevelName;
        if (Core.LevelManager?.InsideChangeLevel != false || string.IsNullOrEmpty(room))
            return;

        string pontiffEvent = room switch
        {
            "D01Z01S03" => "PONTIFF_ALBERO_EVENT",
            "D08Z01S01" => "PONTIFF_BRIDGE_EVENT",
            "D04Z02S15" => "PONTIFF_KEY1_USED",
            "D05Z01S15" => "PONTIFF_KEY2_USED",
            "D02Z03S19" => "PONTIFF_KEY3_USED",
            _ => null
        };
        if (flag == pontiffEvent)
        {
            ReleasePontiffDoor(room, flag);
            return;
        }

        int location = room switch
        {
            "D20Z01S05" => 1,
            "D02Z03S23" => 2,
            "D06Z01S18" => 3,
            "D09BZ01S01" => 4,
            _ => 0
        };
        if (location == 0)
            return;
        string activation = "SANTOS_AMANECIDA_LOCATION" + location + "_ACTIVATED";
        if ((flag == activation || flag == JibraelAccepted) && Core.Events.GetFlag(activation))
            RefreshJibrael(room, location);
    }

    private static void ReleasePontiffDoor(string room, string flag)
    {
        foreach (var machine in UnityEngine.Object.FindObjectsOfType<PlayMakerFSM>())
        {
            if ((machine.gameObject.name != "PontiffEventController" &&
                machine.gameObject.name != "PontiffEventController2") ||
                !BreakableSyncManager.IsRoomLayer(room, machine.gameObject.scene.name))
                continue;

            var fsm = machine.Fsm;
            if (fsm?.Variables.FindFsmString("Pontiff event flag")?.Value != flag ||
                fsm.ActiveStateName?.StartsWith("Disable door, wait for trigger enter", StringComparison.Ordinal) != true ||
                fsm.GetState("Disable trigger") == null)
                continue;

            var door = fsm.Variables.FindFsmGameObject("Scene door")?.Value;
            if (door != null)
                door.SetActive(true);
            fsm.SetState("Disable trigger");
        }
    }

    private static void RefreshJibrael(string room, int location)
    {
        string check = "Is Santos on location " + location + "?";
        foreach (var machine in UnityEngine.Object.FindObjectsOfType<PlayMakerFSM>())
        {
            if (machine.gameObject.name != "Santos" || !BreakableSyncManager.IsRoomLayer(room, machine.gameObject.scene.name))
                continue;

            var fsm = machine.Fsm;
            if (fsm?.Variables.FindFsmInt("Location")?.Value == location &&
                (fsm.ActiveStateName == "Interaction with NPC" || fsm.ActiveStateName == "Interaction with NPC 2") &&
                fsm.GetState(check) != null)
                fsm.SetState(check);
        }
    }
}
