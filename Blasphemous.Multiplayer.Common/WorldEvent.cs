namespace Blasphemous.Multiplayer.Common;

public sealed class WorldEvent
{
    public const string RequestMessage = "world-event-request";
    public const string StateMessage = "world-event";
    public const string ConfessorSideRoom = "D19Z01S05";
    public const string ConfessorReadyMessage = "confessor-intro-ready";
    public const string ConfessorSideMessage = "confessor-wave-side";
    public const byte Waiting = 0;
    public const byte Started = 1;
    public const byte Resumed = 2;
    public const byte Finished = 3;

    public const string CounterRoom = "D01BZ01S01";

    private static readonly WorldEvent[] Events =
    {
        new("D01Z04S07", "chest", "ChestAmbush", "ChestAmbushCombat",
            "ReceiveInteraction", "Close gate", "Open Gate", null),
        new("D01Z04S11", "chest", "ChestAmbush", "ChestAmbushCombat",
            "ReceiveInteraction", "Close gates and start checking dead enemies", "Open Gate and set flag", "D01Z04S11_CHESTTRIGGER"),
        new("D03Z02S03", "bell", "Switch", "INITIAL",
            "Wait for breakable", "Block player, wait", "Raise flag", "BELL_ACTIVATED",
            anchor: "Bell_Event_Collision", quiet: "Remove floor and show blood platforms"),
        new("D03Z02S13", "elevator", "CombatChallenge", "Combat arena",
            "Check if challenge completed", "Activate this enemy", "Combat is over", "D03Z02S13_CHALLENGEOVER",
            quiet: "Don't spawn enemies"),
        new("D03Z03S03", "ghosts", "CombatChallenge", "Combat arena",
            "Wait for player", "Close Gates", "Combat is over", "D03Z03S03_GHOSTKNIGHT"),
        new("D03Z03S05", "mixed", "CreateArena", "StartArena",
            "Wait for player to touch the trigger", "Close both gates", "Combat is over", "D03Z03S05_MIXEDCOMBATROUND2_TOP",
            resume: "Close gates", resumeFlag: "D03Z03S05_MIXEDCOMBATROUND1_TOP"),
        new("D03Z03S12", "ghosts", "CombatChallenge", "Combat arena",
            "Wait for player", "Close Gates", "Combat is over", "D03Z03S12_GHOSTARENA"),
        new("D06Z01S03", "roof", "CombatChallenge", "Combat arena",
            "Wait for player", "Close Gates", "Set flag and wait", "D06Z01S03_CombatCompleted", openGates: "Open gates"),
        new("D06Z01S06", "roof-west", "CombatChallenge", "Combat arena",
            "Wait for player", "Close Gates", "Set flag and wait a moment", "D06Z01S06a_CombatCompleted", openGates: "Open gates"),
        new("D06Z01S06", "roof-east", "CombatChallenge2", "Combat arena",
            "Wait for player", "Close Gates", "Combat is over", "D06Z01S06b_CombatCompleted"),
        new("D06Z01S20", "roof", "CombatChallenge", "Combat arena",
            "Wait for player", "Close Gates", "Combat is over", "D06Z01S20_CombatCompleted"),
        new("D06Z01S21", "roof", "CombatChallenge", "Combat arena",
            "Wait for player", "Close Gates", "Set flag and wait", "D06Z01S21_CombatCompleted", openGates: "Open gates"),
        CounterStage(1), CounterStage(2), CounterStage(3), CounterStage(4), CounterStage(5),
        Confessor("D19Z01S01"),
        Confessor("D19Z01S02"),
        Confessor("D19Z01S03"),
        Confessor("D19Z01S04"),
        Confessor(ConfessorSideRoom, quiet: "Disable traps"),
        Confessor("D19Z01S06", "Disable traps"),
        Confessor("D19Z01S07", "Disable traps"),
    };

    public string Room { get; }
    public string Id { get; }
    public string ObjectName { get; }
    public string Machine { get; }
    public string Wait { get; }
    public string Start { get; }
    public string End { get; }
    public string Flag { get; }
    public string OpenGates { get; }
    public string Resume { get; }
    public string ResumeFlag { get; }
    public string Anchor { get; }
    public string Quiet { get; }
    public string CounterExitGate { get; }
    public bool IsBell => Id == "bell";
    public bool IsElevator => Id == "elevator";
    public bool IsConfessor => Id == "confessor";
    public bool GatherInRoom => IsElevator || IsConfessor;

    private WorldEvent(string room, string id, string objectName, string machine, string wait, string start, string end,
        string flag, string openGates = null, string resume = null, string resumeFlag = null, string anchor = null,
        string quiet = null, string counterExitGate = null)
    {
        Room = room;
        Id = id;
        ObjectName = objectName;
        Machine = machine;
        Wait = wait;
        Start = start;
        End = end;
        Flag = flag;
        OpenGates = openGates ?? end;
        Resume = resume;
        ResumeFlag = resumeFlag;
        Anchor = anchor;
        Quiet = quiet;
        CounterExitGate = counterExitGate;
    }

    // Each entrance has its own trigger. A separate DeadCount FSM opens the
    // even-numbered exits and owns all kill thresholds and camera events.
    private static WorldEvent CounterStage(int stage) =>
        new(CounterRoom, "stage" + stage, "TRIGGER_Challenge" + stage, "StartCombat" + stage,
            "Player enters the arena", "Close Gate", null, null, counterExitGate: "Gate" + (2 * stage));

    private static WorldEvent Confessor(string room, string end = "Check if Penitent is alive", string quiet = null) =>
        new(room, "confessor", "Arena_ConfessorArenaLogic", "Arena Logic",
            "Wait for level to load", "FadeIn and camera position", end, null, quiet: quiet);

    public static WorldEvent Find(string room, string id)
    {
        foreach (var item in Events)
            if (item.Room == room && item.Id == id)
                return item;
        return null;
    }

    public static WorldEvent Match(string room, string objectName, string machine)
    {
        foreach (var item in Events)
            if (item.Room == room && item.ObjectName == objectName && item.Machine == machine)
                return item;
        return null;
    }

    public static bool HasEvents(string room)
    {
        foreach (var item in Events)
            if (item.Room == room)
                return true;
        return false;
    }

    public bool CanAdvance(byte previous, byte next) =>
        (previous == Waiting && (next == Started || (next == Resumed && Resume != null))) ||
        (IsConfessor && previous == Started && next == Resumed) ||
        (IsRunning(previous) && next == Finished && (!IsConfessor || previous == Resumed));

    public static bool IsRunning(byte phase) => phase == Started || phase == Resumed;
}
