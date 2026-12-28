using System;

namespace Blasphemous.Multiplayer.Common;

public enum ElevatorUpdate : byte
{
    Initial,
    Changed,
    Departed,
    Snapshot,
    ShaftSettled,
}

public static class ElevatorState
{
    private const byte ShaftCabinCount = 3;
    public const byte MountainsCentralCallLever = 4;
    public const byte AlberoCallLever = 5;
    internal const byte LowerBridge = 15;
    internal const byte UpperBridge = 17;
    public const byte Unknown = byte.MaxValue;
    public const string MotionPrefix = "coop/world-motion/";
    private enum Kind : byte { Cabin, Lever, MultiFloor, ScriptedCabin, Gate }

    public const byte LeverInactive = 8;
    public const byte LeverLocked = 16;

    private readonly struct Entry
    {
        internal readonly string Room;
        internal readonly string Id;
        internal readonly Kind Type;
        internal readonly byte FloorCount;
        internal readonly byte Cabin;

        internal Entry(string room, string id, Kind type, byte floorCount = 2, byte cabin = Unknown)
        {
            Room = room;
            Id = id;
            Type = type;
            FloorCount = floorCount;
            Cabin = cabin;
        }
    }

    private static readonly Entry[] Entries =
    {
        new("D02Z02S11", "e78fa0c2-ba1f-40f4-97cc-394162f84d7c", Kind.Cabin),
        new("D02Z02S11", "021279f6-834c-4c4f-9f33-65de7d3c9157", Kind.Cabin),
        new("D01Z02S03", "5a7e307d-7267-4dfd-a45d-6819827ab852", Kind.Cabin),
        new("D02Z02S11", "87111be1-0844-4c78-852f-0af6723f2ad5", Kind.Lever),
        new("D02Z02S11", "9581af91-a526-45e2-9b50-f4ffb037d224", Kind.Lever),
        new("D01Z02S03", "95efc42a-3066-4226-989b-34401e4e9853", Kind.Lever),

        new("D02Z03S10", "4c225516-0ccc-4c24-8a18-f5efbc33df28", Kind.Lever),
        new("D02Z03S10", "7c908830-91c2-40ef-a98c-74da72e0af3d", Kind.Cabin),
        new("D02Z03S10", "0d09e5b3-e3cd-4b8b-b9bc-9645aaa2b928", Kind.Cabin),
        new("D02Z03S10", "ec71860a-fc5f-47ba-8620-d9a8d7481d8b", Kind.Lever),
        new("D04Z02S24", "9bfde0b0-4d13-4343-bc77-b77168645db1", Kind.Lever),
        new("D04Z02S24", "780be3ad-ee33-4d32-a212-36606bdd1e5a", Kind.Cabin),
        new("D04Z02S24", "9c35d623-be91-4be0-b9f9-69e9c29042b5", Kind.Lever),
        new("D06Z01S01", "14b5e15b-2178-4677-8a54-468d5496037d", Kind.Lever),
        new("D06Z01S01", "fc76ec10-a6e2-4465-ade0-642520e84efc", Kind.Lever),
        new("D06Z01S01", "d823ecd7-4754-449e-b3fd-ad7b7e886024", Kind.MultiFloor, 5),
        new("D06Z01S19", "87c42d0a-fd89-49f1-a95a-a0d4c7e6c66a", Kind.Lever),
        new("D06Z01S19", "c139da9b-dfcc-40ec-be9b-21f3577e62c9", Kind.MultiFloor, 2),
        new("D09Z01S02", "69d6cd12-2c3f-437f-b6dc-ab93ac340b50", Kind.Cabin),
        new("D09Z01S02", "5add5f9e-c290-4c0c-9a93-3728584f015b", Kind.Lever),
        new("D09Z01S02", "213379f6-1168-4c0a-bc99-e6118bce5a48", Kind.Lever),
        new("D09Z01S06", "89b44dbc-a38d-42a7-8c93-e29f133b727b", Kind.Cabin),
        new("D09Z01S06", "0d09e5b3-e3cd-4b8b-b9bc-9645aaa2b928", Kind.Cabin),
        new("D09Z01S06", "4c225516-0ccc-4c24-8a18-f5efbc33df28", Kind.Lever),
        new("D09Z01S06", "750793a6-38aa-4a03-9f01-15554122667c", Kind.Lever),
        new("D09Z01S08", "fb1413b7-c71a-45d4-a2e2-44f111389cf8", Kind.Lever),
        new("D09Z01S08", "389c65c2-a2e2-4708-8735-101458c76002", Kind.Lever),
        new("D09Z01S08", "81ed663e-1c9a-4d13-a6b3-82c7db36c0b8", Kind.Cabin),
        new("D09Z01S09", "9631225d-be47-421a-94cf-99505d28c654", Kind.Lever),
        new("D09Z01S09", "736417c2-f924-465d-96da-c6ea6e3c54e3", Kind.Cabin),
        new("D09Z01S09", "678eca21-3cde-4d2a-a44e-70998b1876a9", Kind.Lever),
        new("D09Z01S09", "5aa6c5c4-d6c2-445a-a6f9-10838c8e6043", Kind.Cabin),
        new("D09Z01S10", "6f938b8f-02a0-4fa8-aff5-c39da38ae7a6", Kind.Lever),
        new("D09Z01S10", "552ef993-558c-4b08-b203-ddc59d421482", Kind.Lever),
        new("D09Z01S10", "75f55665-7da5-4e31-8722-802ac09966ef", Kind.Lever),
        new("D09Z01S10", "b3d4ca85-b5f1-4928-9407-0c7d31d4eba9", Kind.Cabin),
        new("D09Z01S10", "62c12669-9083-4eef-a014-b34d8249d18d", Kind.Cabin),
        new("D07Z01S03", "d823ecd7-4754-449e-b3fd-ad7b7e886024", Kind.ScriptedCabin),
        new("D01Z05S25", "9bfde0b0-4d13-4343-bc77-b77168645db1", Kind.Lever),
        new("D01Z05S25", "780be3ad-ee33-4d32-a212-36606bdd1e5a", Kind.Cabin),
        new("D01Z05S25", "9c35d623-be91-4be0-b9f9-69e9c29042b5", Kind.Lever),
        new("D05Z01S21", "a1ebd732-8377-45e6-96a5-3adee8e7fdc3", Kind.Lever),
        new("D05Z01S21", "da22dfee-0be6-4b78-8272-779502815dd8", Kind.Lever),
        new("D05Z01S21", "b448d90f-5333-413f-a520-8801addc6f43", Kind.Cabin),

        // Reversible gates operated by the elevator's arrival and departure scripts.
        new("D04Z02S24", "6aa4b846-441a-4be6-8786-49a915b0df97", Kind.Gate, cabin: 11),
        new("D01Z05S25", "6aa4b846-441a-4be6-8786-49a915b0df97", Kind.Gate, cabin: 39),
        new("D05Z01S21", "17b487db-fb2c-4ac2-ace2-0017b67a7eda", Kind.Gate, cabin: 43),
        new("D05Z01S21", "c1c68418-eb19-48f6-8bf6-fc979b8df329", Kind.Gate, cabin: 43),
        new("D02Z02S11", "835afc15-8de9-47bf-9057-54a0f23d69c6", Kind.Gate, cabin: 1),
    };

    public static byte Find(string room, string id)
    {
        for (int index = 0; index < Entries.Length; index++)
            if (Entries[index].Room == room && Entries[index].Id == id)
                return (byte)index;
        return Unknown;
    }

    public static bool HasObjects(string room)
    {
        foreach (var entry in Entries)
            if (entry.Room == room)
                return true;
        return false;
    }

    public static bool IsInRoom(byte index, string room) => index < Entries.Length && Entries[index].Room == room;
    public static string Id(byte index) => Entries[index].Id;
    public static string Room(byte index) => Entries[index].Room;
    public static byte PairedCabin(byte index) => index == 0 ? (byte)2 : index == 2 ? (byte)0 : Unknown;
    public static byte ShaftCabin(string room) => IsInRoom(0, room) ? (byte)0 : IsInRoom(2, room) ? (byte)2 : Unknown;
    public static byte ShaftCabinForLever(byte index) =>
        index == MountainsCentralCallLever ? (byte)0 : index == AlberoCallLever ? (byte)2 : Unknown;
    public static bool IsShaftLever(byte index) => ShaftCabinForLever(index) != Unknown;
    // Paired cabins encode physical height (0 low, 1 high), regardless of the native direction.
    public static byte ConnectionFloor(byte index) => index == 0 ? (byte)0 : (byte)1;
    public static bool NeedsShaftArrivalFix(byte index) => index < ShaftCabinCount;
    public static bool IsCabin(byte index) =>
        index < Entries.Length && (Entries[index].Type == Kind.Cabin || IsScriptedCabin(index));
    public static bool IsScriptedCabin(byte index) => index < Entries.Length && Entries[index].Type == Kind.ScriptedCabin;
    public static bool IsMultiFloor(byte index) => index < Entries.Length && Entries[index].Type == Kind.MultiFloor;
    public static bool HasMultiFloor(string room) => IsInRoom(LowerBridge, room) || IsInRoom(UpperBridge, room);
    public static bool IsRooftopMainLever(byte index) => IsLever(index) && IsInRoom(index, Room(LowerBridge));
    public static bool IsLever(byte index) => index < Entries.Length && Entries[index].Type == Kind.Lever;
    public static bool IsGate(byte index) => index < Entries.Length && Entries[index].Type == Kind.Gate;
    public static bool IsControl(byte index) => IsLever(index) || IsGate(index);
    // The passage scripts change availability for the player entering through a specific door.
    public static bool SyncLeverAvailability(byte index) => IsLever(index) && index > AlberoCallLever &&
        Entries[index].Room != "D02Z03S10" && Entries[index].Room != "D09Z01S06";

    public static byte GateCabin(byte index) => IsGate(index) ? Entries[index].Cabin : Unknown;

    public static bool IsValidState(byte index, byte value) => index < Entries.Length &&
        (IsLever(index) ? value <= (SyncLeverAvailability(index) ? 7 | LeverInactive | LeverLocked : 7)
            : value < Entries[index].FloorCount);

    public static bool TryReadTripId(string token, out Guid id)
    {
        id = Guid.Empty;
        if (token == null || token.Length != 32)
            return false;
        foreach (char digit in token)
            if (!Uri.IsHexDigit(digit))
                return false;
        id = new Guid(token);
        return id != Guid.Empty;
    }
}
