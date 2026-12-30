namespace Blasphemous.Multiplayer.Common;

public enum RoomEncounterKind
{
    None,
    Perpetva,
    ElderBrothers,
    PrisonAmbush
}

public static class RoomEncounter
{
    public const string ReadinessId = "@room-encounter";
    public const string StateMessage = "encounter";
    public const string RequestMessage = "encounter-request";
    public const string WaitMessage = "encounter-wait";
    public const string LightningMessage = "encounter-lightning";

    public const byte Waiting = 0;
    public const byte Started = 1;
    public const byte LayoutChanged = 2;
    public const byte Won = 3;
    public const byte Lost = 4;

    public static RoomEncounterKind Find(string scene) => scene switch
    {
        "D03Z01S06" => RoomEncounterKind.Perpetva,
        "D09Z01S01" => RoomEncounterKind.ElderBrothers,
        "D09Z01S08" => RoomEncounterKind.PrisonAmbush,
        _ => RoomEncounterKind.None
    };

    public static bool IsFinished(byte phase) => phase == Won || phase == Lost;

    public static bool CanAdvance(RoomEncounterKind kind, byte previous, byte next)
    {
        if (kind == RoomEncounterKind.None)
            return false;

        return previous switch
        {
            Waiting => next == Started,
            Started when kind == RoomEncounterKind.PrisonAmbush => next == LayoutChanged,
            Started => next == Won || (kind == RoomEncounterKind.Perpetva &&
                (next == LayoutChanged || next == Lost)),
            LayoutChanged => (kind == RoomEncounterKind.PrisonAmbush && next == Won) ||
                (kind == RoomEncounterKind.Perpetva && IsFinished(next)),
            _ => false
        };
    }
}
