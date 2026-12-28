using System;
using System.Text;

namespace Blasphemous.Multiplayer.Common;

public sealed class GuiltFragmentState
{
    public const int MaxRoomLength = 32;
    private const int CoordinatesLength = 20;
    public readonly string Room;
    public float X, Y, Z;
    public int CellX = int.MinValue, CellY = int.MinValue;

    public GuiltFragmentState(string room)
    {
        Room = room;
    }

    public static byte[] Encode(byte color, GuiltFragmentState[] fragments)
    {
        int size = 2;
        foreach (var fragment in fragments)
            size += 1 + fragment.Room.Length + CoordinatesLength;
        var data = new byte[size];
        data[0] = color;
        data[1] = (byte)fragments.Length;
        int offset = 2;
        for (int i = 0; i < fragments.Length; i++)
        {
            var fragment = fragments[i];
            data[offset++] = (byte)fragment.Room.Length;
            Encoding.ASCII.GetBytes(fragment.Room).CopyTo(data, offset);
            offset += fragment.Room.Length;
            BitConverter.GetBytes(fragment.X).CopyTo(data, offset);
            BitConverter.GetBytes(fragment.Y).CopyTo(data, offset + 4);
            BitConverter.GetBytes(fragment.Z).CopyTo(data, offset + 8);
            BitConverter.GetBytes(fragment.CellX).CopyTo(data, offset + 12);
            BitConverter.GetBytes(fragment.CellY).CopyTo(data, offset + 16);
            offset += CoordinatesLength;
        }
        return data;
    }

    public static bool HasValidHeader(byte[] data, int offset)
    {
        if (offset < 0 || data.Length - offset < 2 || data[offset] >= Protocol.PlayerColorCount)
            return false;
        int count = data[offset + 1];
        offset += 2;
        for (int i = 0; i < count; i++)
        {
            if (offset >= data.Length)
                return false;
            int length = data[offset++];
            if (length < 1 || length > MaxRoomLength || data.Length - offset < length + CoordinatesLength)
                return false;
            offset += length + CoordinatesLength;
        }
        return offset == data.Length;
    }

    public static GuiltFragmentState[] Decode(byte[] data, int start)
    {
        var fragments = new GuiltFragmentState[data[start + 1]];
        int offset = start + 2;
        for (int i = 0; i < fragments.Length; i++)
        {
            int length = data[offset++];
            string room = Encoding.ASCII.GetString(data, offset, length);
            offset += length;
            fragments[i] = new GuiltFragmentState(room)
            {
                X = BitConverter.ToSingle(data, offset),
                Y = BitConverter.ToSingle(data, offset + 4),
                Z = BitConverter.ToSingle(data, offset + 8),
                CellX = BitConverter.ToInt32(data, offset + 12),
                CellY = BitConverter.ToInt32(data, offset + 16)
            };
            offset += CoordinatesLength;
        }
        return fragments;
    }
}
