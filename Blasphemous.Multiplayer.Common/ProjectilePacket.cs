using System;
using System.IO;
using System.Text;

namespace Blasphemous.Multiplayer.Common;

public enum ShotKind : byte
{
    Begin, Frame, Key, Seed, End, Hit, Trail, ImpactSound, ImpactParticle,
    Probe, Echo, Body, Claim
}

// Motion parameters are checkpoints, not instructions to run an arbitrary game method.
// Every pose can become a Seed, including a datagram received during loading.
public enum ShotMotion : byte
{
    Sampled, Straight, Accelerated, Boomerang, Ballistic, Guided, Bounce, Curve, Spline, Mine
}

// Sequence numbers are per flight, not per datagram. Every frame is standalone.
public sealed class ProjectilePacket
{
    public ShotKind Kind;
    public string Room = "", Sender = "", Id = "", Visual = "", Material = "", State = "", Launcher = "", Extra = "";
    public int Version, Sequence, Layer, Order, Animation, First, Last, BodyId;
    public float Stamp, X, Y, Z, Rotation, ScaleX, ScaleY, Vx, Vy, Phase, Speed, Fraction, EchoTime;
    public byte Flags;
    // Only non-damaging enemy VFX carry clip corrections after Begin.
    public const byte EnemyEffectFlag = 128;
    public bool EnemyEffect => (Flags & (EnemyEffectFlag | 32)) == EnemyEffectFlag;
    public ShotMotion Motion;
    public string Template = "";
    public byte Stage;
    public float OriginX, OriginY, TargetX, TargetY, LaunchSpeed, PhaseTime, Gravity, AccelX, AccelY;
    public uint Tint = uint.MaxValue;
    public byte[] Shape;
    public bool Pose => (byte)Kind <= (byte)ShotKind.Seed;
    public bool FromObserver => Kind == ShotKind.Body || Kind == ShotKind.Claim || Kind == ShotKind.Probe;
    public bool Terminal => Kind == ShotKind.End || Kind == ShotKind.Hit;

    public byte[] Encode()
    {
        using var stream = new MemoryStream(160);
        using var w = new BinaryWriter(stream, Encoding.UTF8);
        w.Write((byte)Kind);
        w.Write(Room); w.Write(Version); w.Write(Sender); w.Write(Id);
        w.Write(Sequence); w.Write(Stamp);
        if (Pose)
        {
            w.Write(X); w.Write(Y); w.Write(Z); w.Write(Rotation); w.Write(ScaleX); w.Write(ScaleY);
            w.Write(Vx); w.Write(Vy); w.Write(Flags); w.Write(Layer); w.Write(Order);
            w.Write(Visual); w.Write(Material); w.Write(Tint); w.Write(State);
            w.Write((byte)Motion);
            w.Write(Template);
            switch (Motion)
            {
                case ShotMotion.Boomerang:
                    w.Write(OriginX); w.Write(OriginY); w.Write(TargetX); w.Write(TargetY);
                    w.Write(LaunchSpeed); w.Write(Stage); w.Write(PhaseTime);
                    break;
                case ShotMotion.Bounce:
                case ShotMotion.Ballistic: w.Write(Gravity); break;
                case ShotMotion.Accelerated: w.Write(AccelX); w.Write(AccelY); break;
            }
            w.Write(Shape != null);
            if (Shape != null) w.Write(Shape);
            if (Kind == ShotKind.Begin) w.Write(Launcher);
            if (Kind == ShotKind.Begin || EnemyEffect)
            {
                w.Write(Animation); w.Write(Phase); w.Write(Speed);
            }
        }
        else switch (Kind)
        {
            case ShotKind.Hit:
            case ShotKind.ImpactSound:
                w.Write(X); w.Write(Y); w.Write(Z);
                if (Kind == ShotKind.ImpactSound) w.Write(Extra);
                break;
            case ShotKind.Trail:
            case ShotKind.ImpactParticle:
                w.Write(Extra); break;
            case ShotKind.Echo:
                w.Write(EchoTime); w.Write(Extra); break;
            case ShotKind.Body:
                w.Write(X); w.Write(Y); w.Write(ScaleX); w.Write(ScaleY); w.Write(Flags); break;
            case ShotKind.Claim:
                w.Write(X); w.Write(Y); w.Write(First); w.Write(Last); w.Write(Fraction); w.Write(BodyId); w.Write(Flags); break;
        }
        w.Flush();
        return stream.Length <= 4096 ? stream.ToArray() : null;
    }

    private static float Number(BinaryReader reader)
    {
        float x = reader.ReadSingle();
        if (float.IsInfinity(x) || float.IsNaN(x)) throw new IOException("Non-finite projectile value.");
        return x;
    }

    public static ProjectilePacket Decode(byte[] data)
    {
        if (data == null || data.Length < 17 || data.Length > 4096) return null;
        try
        {
            using var input = new MemoryStream(data);
            using var r = new BinaryReader(input, Encoding.UTF8);
            var p = new ProjectilePacket { Kind = (ShotKind)r.ReadByte(), Room = r.ReadString(),
                Version = r.ReadInt32(), Sender = r.ReadString(), Id = r.ReadString(),
                Sequence = r.ReadInt32(), Stamp = Number(r) };
            if ((byte)p.Kind > (byte)ShotKind.Claim || p.Room.Length == 0 || p.Room.Length > 128 ||
                p.Sender.Length > 255 || p.Version <= 0 || p.Id.Length > 96 || p.Stamp < 0 ||
                (p.Id.Length == 0 && p.Kind != ShotKind.Probe && p.Kind != ShotKind.Echo && p.Kind != ShotKind.Body) ||
                p.Sequence <= 0) return null;
            if (p.Pose)
            {
                p.X = Number(r); p.Y = Number(r); p.Z = Number(r); p.Rotation = Number(r);
                p.ScaleX = Number(r); p.ScaleY = Number(r); p.Vx = Number(r); p.Vy = Number(r);
                p.Flags = r.ReadByte(); p.Layer = r.ReadInt32(); p.Order = r.ReadInt32();
                p.Visual = r.ReadString(); p.Material = r.ReadString(); p.Tint = r.ReadUInt32(); p.State = r.ReadString();
                if (p.Visual.Length == 0 || (p.State.Length != 0 && !Protocol.TryReadProjectileVisual(p.State, out _))) return null;
                p.Motion = (ShotMotion)r.ReadByte();
                p.Template = r.ReadString();
                if ((byte)p.Motion > (byte)ShotMotion.Mine ||
                    (p.Template.Length != 0 && p.Template.Length != 8) ||
                    ((p.Flags & 32) == 0 && (p.Motion != ShotMotion.Sampled || p.Template.Length != 0))) return null;
                switch (p.Motion)
                {
                    case ShotMotion.Boomerang:
                        p.OriginX = Number(r); p.OriginY = Number(r); p.TargetX = Number(r); p.TargetY = Number(r);
                        p.LaunchSpeed = Number(r); p.Stage = r.ReadByte(); p.PhaseTime = Number(r);
                        if (p.Stage > 3 || p.LaunchSpeed < 0f || p.LaunchSpeed > 1000f || p.PhaseTime < 0f) return null;
                        break;
                    case ShotMotion.Bounce:
                    case ShotMotion.Ballistic: p.Gravity = Number(r); break;
                    case ShotMotion.Accelerated: p.AccelX = Number(r); p.AccelY = Number(r); break;
                }
                if (r.ReadBoolean())
                {
                    p.Shape = r.ReadBytes(26);
                    if (p.Shape.Length != 26 || BitConverter.ToInt32(p.Shape, 2) != p.Sequence) return null;
                }
                if (p.Kind == ShotKind.Begin) p.Launcher = r.ReadString();
                if (p.Kind == ShotKind.Begin || p.EnemyEffect)
                {
                    p.Animation = r.ReadInt32(); p.Phase = Number(r); p.Speed = Number(r);
                }
                if (p.EnemyEffect && (p.Shape != null || (p.Flags & 8) != 0)) return null;
            }
            else switch (p.Kind)
            {
                case ShotKind.Hit:
                case ShotKind.ImpactSound:
                    p.X = Number(r); p.Y = Number(r); p.Z = Number(r);
                    if (p.Kind == ShotKind.ImpactSound) p.Extra = r.ReadString();
                    break;
                case ShotKind.Trail:
                case ShotKind.ImpactParticle:
                    p.Extra = r.ReadString(); break;
                case ShotKind.Echo:
                    p.EchoTime = Number(r); p.Extra = r.ReadString(); break;
                case ShotKind.Body:
                    p.X = Number(r); p.Y = Number(r); p.ScaleX = Number(r); p.ScaleY = Number(r); p.Flags = r.ReadByte();
                    if (p.ScaleX < 0 || p.ScaleY < 0 || p.ScaleX > 8 || p.ScaleY > 8) return null;
                    break;
                case ShotKind.Claim:
                    p.X = Number(r); p.Y = Number(r); p.First = r.ReadInt32(); p.Last = r.ReadInt32();
                    p.Fraction = Number(r); p.BodyId = r.ReadInt32(); p.Flags = r.ReadByte();
                    if (p.First <= 0 || p.Last < p.First || p.Last - p.First > 12 ||
                        p.Fraction < 0 || p.Fraction > 1 || p.BodyId <= 0) return null;
                    break;
            }
            return input.Position == input.Length ? p : null;
        }
        catch (Exception ex) when (ex is IOException || ex is FormatException || ex is ArgumentException ||
                                   ex is OverflowException) { return null; }
    }
}
