using System;
using System.Collections.Generic;
using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Common;
using Blasphemous.Multiplayer.Common.Enums;
using Blasphemous.Multiplayer.Server;
using Steamworks;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.Steam;

// One instance per Steam connection. Only Push can run on the TCP reader thread.
// Channel zero keeps the original reliable frame stream. Channel one contains
// complete, periodically refreshed poses, fenced by room and movement transitions.
internal sealed class SteamPeerTraffic
{
    internal const int Control = 0, Motion = 1;
    private const int Header = 8, Datagram = 1100, Batch = 48 * 1024;
    private const int MaxControl = Protocol.MaxWorldBaselineBytes + 1024 * 1024;
    private readonly object _gate = new();
    private readonly bool _server;
    private readonly List<byte> _stream = new();
    private readonly Queue<byte[]> _ordered = new();
    private readonly Dictionary<string, byte[]> _poses = new();
    private int _bytes, _epoch, _receivedEpoch, _sequence, _lastSequence;
    private int _replaced, _skipped;
    private float _nextLog, _retryAt;
    private bool _overflow;
    private long _queuedAt;

    internal SteamPeerTraffic(bool server) => _server = server;

    private static bool Fence(NetworkType type, int size, bool fromServer, byte first) =>
        type == NetworkType.EnterScene || type == NetworkType.LeaveScene ||
        type == NetworkType.Team || type == NetworkType.WorldReset || type == NetworkType.PositionSeed ||
        type == NetworkType.BossIntroStart || type == NetworkType.BossFightStart ||
        type == NetworkType.Intro || type == NetworkType.Connection ||
        (type == NetworkType.Position && size == (fromServer ? first + 10 : 9));

    private static string Key(NetworkType type, byte[] bytes, int start, int length, bool fromServer)
    {
        if (type != NetworkType.Position && type != NetworkType.PlayerAudio && type != NetworkType.BossState && type != NetworkType.Projectile)
            return null;
        if (length + 3 + Header > Datagram) return null;
        var payload = new byte[length];
        Buffer.BlockCopy(bytes, start, payload, 0, length);
        return ClientSendQueue.PeriodicKey(type, payload, fromServer);
    }

    internal void Push(byte[] chunk)
    {
        if (chunk == null || chunk.Length == 0) return;
        lock (_gate)
        {
            if (_overflow) return;
            _stream.AddRange(chunk);
            int i = 0;
            while (_stream.Count - i >= 3)
            {
                int size = _stream[i] | (_stream[i + 1] << 8);
                if (_stream.Count - i < size + 3) break;
                var frame = new byte[size + 3];
                _stream.CopyTo(i, frame, 0, frame.Length);
                i += frame.Length;
                var type = (NetworkType)frame[2];
                if (Fence(type, size, _server, size > 0 ? frame[3] : (byte)0))
                {
                    _epoch++;
                    _poses.Clear();
                }
                string key = Key(type, frame, 3, size, _server);
                if (key != null)
                {
                    if (_poses.ContainsKey(key)) _replaced++;
                    else if (_poses.Count >= 1024) { _skipped++; continue; }
                    _poses[key] = frame;
                    continue;
                }
                if (_bytes + frame.Length > MaxControl || _ordered.Count >= 8192)
                {
                    _overflow = true;
                    _stream.Clear();
                    return;
                }
                if (_ordered.Count == 0) _queuedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                _ordered.Enqueue(frame);
                _bytes += frame.Length;
            }
            if (i != 0) _stream.RemoveRange(0, i);
        }
    }

    // A failed reliable send must leave the entire batch at the head of the queue.
    internal bool Flush(CSteamID peer)
    {
        lock (_gate)
        {
            if (_overflow) return false;
            float now = Time.realtimeSinceStartup;
            if (now < _retryAt) return true;
            double age = _ordered.Count == 0 ? 0 :
                (System.Diagnostics.Stopwatch.GetTimestamp() - _queuedAt) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            if (age >= 250 || _bytes > 128 * 1024 || _skipped != 0) Warn(now, "backlog", age);
            int batches = 0;
            while (_ordered.Count != 0 && batches++ < 4)
            {
                int count = 0, length = 0;
                foreach (var item in _ordered)
                {
                    if (count > 0 && length + item.Length > Batch) break;
                    count++;
                    length += item.Length;
                }
                var packet = new byte[length];
                int pos = 0;
                foreach (var item in _ordered)
                {
                    Buffer.BlockCopy(item, 0, packet, pos, item.Length);
                    pos += item.Length;
                    if (pos == length) break;
                }
                if (!SteamNetworking.SendP2PPacket(peer, packet, (uint)length, EP2PSend.k_EP2PSendReliable, Control))
                {
                    _retryAt = now + 0.1f;
                    Warn(now, "reliable-send-retry", age);
                    return true;
                }
                while (count-- > 0) _bytes -= _ordered.Dequeue().Length;
            }
            if (_ordered.Count != 0 || _poses.Count == 0) return true;
            var batch = new byte[Datagram];
            int used = Header;
            foreach (var pose in _poses.Values)
            {
                if (used + pose.Length > Datagram)
                {
                    SendPoses(peer, batch, used, now);
                    used = Header;
                }
                Buffer.BlockCopy(pose, 0, batch, used, pose.Length);
                used += pose.Length;
            }
            if (used > Header) SendPoses(peer, batch, used, now);
            _poses.Clear();
            return true;
        }
    }

    private void SendPoses(CSteamID peer, byte[] data, int used, float now)
    {
        Buffer.BlockCopy(BitConverter.GetBytes(_epoch), 0, data, 0, 4);
        Buffer.BlockCopy(BitConverter.GetBytes(++_sequence), 0, data, 4, 4);
        if (!SteamNetworking.SendP2PPacket(peer, data, (uint)used, EP2PSend.k_EP2PSendUnreliable, Motion))
        {
            _skipped++;
            Warn(now, "motion-send", 0);
        }
    }

    private void Warn(float now, string reason, double age)
    {
        if (now < _nextLog) return;
        _nextLog = now + 3f;
        ModLog.Warn($"[CoopPing] {reason} bytes={_bytes} pendingMs={age:0} poses={_poses.Count} replaced={_replaced} skipped={_skipped}");
        _replaced = _skipped = 0;
    }

    // Never pass partial or out-of-order motion data into the reliable TCP parser.
    internal byte[] Accept(byte[] packet, int channel)
    {
        bool motion = channel == Motion;
        if (motion && (packet.Length <= Header || packet.Length > Datagram ||
            BitConverter.ToInt32(packet, 0) != _receivedEpoch ||
            unchecked(BitConverter.ToInt32(packet, 4) - _lastSequence) <= 0))
            return null;
        int sequence = motion ? BitConverter.ToInt32(packet, 4) : 0;
        int i = motion ? Header : 0;
        int epoch = _receivedEpoch, written = 0;
        while (i < packet.Length)
        {
            if (packet.Length - i < 3) return null;
            int size = packet[i] | (packet[i + 1] << 8);
            var type = (NetworkType)packet[i + 2];
            i += 3;
            if (size > packet.Length - i) return null;
            if (motion)
            {
                // Flight lifecycle is reliable. A frame cannot create a flight;
                // room version and per-flight sequence also reject stale updates.
                if (Key(type, packet, i, size, !_server) == null) return null;
                Buffer.BlockCopy(packet, i - 3, packet, written, size + 3);
                written += size + 3;
            }
            else if (Fence(type, size, !_server, size > 0 ? packet[i] : (byte)0))
                epoch++;
            i += size;
        }
        _receivedEpoch = epoch;
        if (!motion) return packet;
        _lastSequence = sequence;
        if (written == 0) return null;
        Array.Resize(ref packet, written);
        return packet;
    }
}
