using System;
using System.Text;

namespace Blasphemous.Multiplayer.Common;

public enum BossReadyStage : byte { Entrance, Combat, Attacks }
public enum BossReadyKind : byte { Request, Ready, Confirmed }

// The server verifies the named guest and the direction of each message.
public sealed class BossReadyPacket
{
    public BossReadyKind Kind;
    public BossReadyStage Stage;
    public int Attempt;
    public string Room, Boss, Guest;

    public byte[] Encode()
    {
        var room = Encoding.UTF8.GetBytes(Room);
        var boss = Encoding.UTF8.GetBytes(Boss);
        var guest = Encoding.UTF8.GetBytes(Guest);
        if (room.Length > 255 || boss.Length > 255 || guest.Length > 255)
            return null;
        var data = new byte[9 + room.Length + boss.Length + guest.Length];
        data[0] = (byte)Kind;
        data[1] = (byte)Stage;
        Buffer.BlockCopy(BitConverter.GetBytes(Attempt), 0, data, 2, 4);
        int i = 6;
        foreach (var field in new[] { room, boss, guest })
        {
            data[i++] = (byte)field.Length;
            Buffer.BlockCopy(field, 0, data, i, field.Length);
            i += field.Length;
        }
        return data;
    }

    public static BossReadyPacket Decode(byte[] data)
    {
        if (data == null || data.Length < 12 || data[0] > (byte)BossReadyKind.Confirmed ||
            data[1] > (byte)BossReadyStage.Attacks)
            return null;
        var packet = new BossReadyPacket { Kind = (BossReadyKind)data[0], Stage = (BossReadyStage)data[1],
            Attempt = BitConverter.ToInt32(data, 2) };
        int i = 6;
        if (packet.Attempt <= 0 || !Read(data, ref i, out packet.Room) ||
            !Read(data, ref i, out packet.Boss) || !Read(data, ref i, out packet.Guest) || i != data.Length)
            return null;
        return packet;
    }

    private static bool Read(byte[] data, ref int index, out string value)
    {
        value = null;
        if (index >= data.Length) return false;
        int size = data[index++];
        if (size == 0 || index + size > data.Length) return false;
        value = Encoding.UTF8.GetString(data, index, size);
        index += size;
        return true;
    }
}
