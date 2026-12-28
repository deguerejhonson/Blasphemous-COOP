using System;
using System.Collections.Generic;

namespace Blasphemous.Multiplayer.Common;

public readonly struct BossAttackAim
{
    public const int Size = 3 * sizeof(float) + 1;

    public readonly float X, Y, Z;
    public readonly bool FacingRight;

    public BossAttackAim(float x, float y, float z, bool facingRight)
    {
        X = x;
        Y = y;
        Z = z;
        FacingRight = facingRight;
    }

    public void WriteTo(List<byte> packet)
    {
        packet.AddRange(BitConverter.GetBytes(X));
        packet.AddRange(BitConverter.GetBytes(Y));
        packet.AddRange(BitConverter.GetBytes(Z));
        packet.Add(FacingRight ? (byte)1 : (byte)0);
    }

    public static bool TryReadOptional(byte[] packet, int offset, out BossAttackAim? aim)
    {
        aim = null;
        if (offset < 0 || offset > packet.Length)
            return false;
        if (offset == packet.Length)
            return true;
        if (packet.Length - offset != Size || packet[offset + Size - 1] > 1)
            return false;

        float x = BitConverter.ToSingle(packet, offset);
        float y = BitConverter.ToSingle(packet, offset + sizeof(float));
        float z = BitConverter.ToSingle(packet, offset + 2 * sizeof(float));
        if (!IsFinite(x) || !IsFinite(y) || !IsFinite(z))
            return false;

        aim = new BossAttackAim(x, y, z, packet[offset + Size - 1] != 0);
        return true;
    }

    private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
}
