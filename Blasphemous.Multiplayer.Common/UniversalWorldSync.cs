using System;

namespace Blasphemous.Multiplayer.Common;

public static class UniversalWorldSync
{
    public const byte Rooftop = 1;
    public const byte Ready = 0;
    public const byte Reserve = 1;
    public const byte Sample = 2;
    public const byte Arrive = 3;

    private static readonly string[] FloorFlags =
    {
        "ELEVATOR_POSITION_1", "ELEVATOR_POSITION_2", "ELEVATOR_POSITION_3",
        "ELEVATOR_POSITION_4", "ELEVATOR_POSITION_FAKE"
    };

    private static readonly string[] UnlockFlags =
    {
        "ELEVATOR_POSITION_2_UNLOCKED", "ELEVATOR_POSITION_3_UNLOCKED", "ELEVATOR_FULL_UNLOCKED"
    };

    public static byte RooftopCabin(string room) =>
        ElevatorState.IsInRoom(ElevatorState.LowerBridge, room) ? ElevatorState.LowerBridge :
        ElevatorState.IsInRoom(ElevatorState.UpperBridge, room) ? ElevatorState.UpperBridge : ElevatorState.Unknown;

    public static byte ProjectFloor(byte cabin, byte floor) =>
        cabin == ElevatorState.LowerBridge ? floor : floor == 3 ? (byte)1 : (byte)0;

    public static byte SharedFloor(byte cabin, byte floor) =>
        cabin == ElevatorState.LowerBridge ? floor : floor == 1 ? (byte)3 : (byte)4;

    public static bool IsFloor(byte floor) => floor < FloorFlags.Length;

    public static bool IsUnlocked(byte floor, byte unlocks)
    {
        int required = (1 << Math.Min((int)floor, 3)) - 1;
        return IsFloor(floor) && (unlocks & required) == required;
    }

    public static string FloorFlag(byte floor) => FloorFlags[floor];
    public static string UnlockFlag(int bit) => UnlockFlags[bit];

    public static byte UnlockMask(string flag)
    {
        int index = Array.IndexOf(UnlockFlags, flag);
        return index < 0 ? (byte)0 : (byte)((1 << (index + 1)) - 1);
    }

    public readonly struct RooftopState
    {
        public const int Length = 19;
        public readonly int Revision, Trip;
        public readonly byte Floor, Destination, Cabin, Unlocks;
        public readonly bool Pilot, Denied;
        public readonly float Progress;

        public RooftopState(int revision, int trip, byte floor, byte destination, byte cabin,
            byte unlocks, bool pilot, bool denied, float progress)
        {
            Revision = revision;
            Trip = trip;
            Floor = floor;
            Destination = destination;
            Cabin = cabin;
            Unlocks = unlocks;
            Pilot = pilot;
            Denied = denied;
            Progress = progress;
        }

        public byte[] Pack()
        {
            var data = new byte[Length];
            data[0] = Rooftop;
            Buffer.BlockCopy(BitConverter.GetBytes(Revision), 0, data, 1, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(Trip), 0, data, 5, 4);
            data[9] = Floor;
            data[10] = Destination;
            data[11] = Cabin;
            data[12] = Unlocks;
            data[13] = Pilot ? (byte)1 : (byte)0;
            data[14] = Denied ? (byte)1 : (byte)0;
            Buffer.BlockCopy(BitConverter.GetBytes(Progress), 0, data, 15, 4);
            return data;
        }

        public static bool TryRead(byte[] data, out RooftopState state)
        {
            state = default;
            if (data.Length != Length || data[0] != Rooftop || !IsFloor(data[9]) || !IsFloor(data[10]) ||
                data[12] > 7 || data[13] > 1 || data[14] > 1)
                return false;
            int revision = BitConverter.ToInt32(data, 1);
            int trip = BitConverter.ToInt32(data, 5);
            float progress = BitConverter.ToSingle(data, 15);
            if (revision <= 0 || trip < 0 || trip > revision || !(progress >= 0 && progress <= 1) ||
                (trip != 0 && !ElevatorState.IsMultiFloor(data[11])))
                return false;
            state = new RooftopState(revision, trip, data[9], data[10], data[11], data[12],
                data[13] == 1, data[14] == 1, progress);
            return true;
        }
    }
}
