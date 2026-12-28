using System;
using System.Text;

namespace Blasphemous.Multiplayer.Common;

public static class MapMark
{
    public const byte Removed = byte.MaxValue;
    private const int HeaderSize = 9;

    public static bool IsManual(byte type) => type >= 4 && type <= 11;

    public static long Cell(int x, int y) => ((long)x << 32) | (uint)y;

    public static byte[] Pack(string map, long cell, byte type)
    {
        byte[] name = Encoding.UTF8.GetBytes(map);
        var data = new byte[HeaderSize + name.Length];
        BitConverter.GetBytes((int)(cell >> 32)).CopyTo(data, 0);
        BitConverter.GetBytes((int)cell).CopyTo(data, 4);
        data[8] = type;
        name.CopyTo(data, HeaderSize);
        return data;
    }

    public static bool TryRead(byte[] data, int offset, out string map, out long cell, out byte type)
    {
        map = string.Empty;
        cell = 0;
        type = Removed;
        int length = data.Length - offset;
        if (offset < 0 || length <= HeaderSize || length > HeaderSize + 128)
            return false;
        type = data[offset + 8];
        if (type != Removed && !IsManual(type))
            return false;
        cell = Cell(BitConverter.ToInt32(data, offset), BitConverter.ToInt32(data, offset + 4));
        map = Encoding.UTF8.GetString(data, offset + HeaderSize, length - HeaderSize);
        return !string.IsNullOrEmpty(map);
    }
}
