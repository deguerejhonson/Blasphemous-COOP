using Blasphemous.Multiplayer.Common;
using Blasphemous.Multiplayer.Common.Enums;
using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace Blasphemous.Multiplayer.Server;

internal enum EnqueueResult
{
    Queued,
    DroppedSnapshot,
    Stopped,
    Overflow
}

internal sealed class ClientSendQueue
{
    public const int MaxPendingBytes = 1024 * 1024;
    private const int MaxPendingFrames = 4096;

    private readonly object _gate = new();
    private readonly TcpClient _client;
    private readonly Action<ClientSendQueue, Exception> _onFailure;
    private readonly LinkedList<QueuedFrame> _frames = new();
    private readonly Dictionary<string, LinkedListNode<QueuedFrame>> _latestState = new();
    private readonly HashSet<NetworkType> _loggedDroppedSnapshots = new();
    private Thread _worker;
    private int _pendingBytes;
    private int _pendingFrames;
    private bool _stopping;

    public string Ip { get; }

    public ClientSendQueue(string ip, TcpClient client, Action<ClientSendQueue, Exception> onFailure)
    {
        Ip = ip;
        _client = client;
        _onFailure = onFailure;
    }

    public void Start()
    {
        _worker = new Thread(SendLoop) { IsBackground = true, Name = "Coop send " + Ip };
        _worker.Start();
    }

    public EnqueueResult Enqueue(NetworkType type, byte[] payload, byte[] frame)
    {
        string stateKey = GetStateKey(type, payload);
        lock (_gate)
        {
            if (_stopping)
                return EnqueueResult.Stopped;

            if (stateKey != null && _latestState.TryGetValue(stateKey, out LinkedListNode<QueuedFrame> previous))
                RemoveFrame(previous);

            while ((_pendingBytes + frame.Length > MaxPendingBytes || _pendingFrames + 1 > MaxPendingFrames) &&
                EvictOldestSnapshot())
            {
            }

            if (_pendingBytes + frame.Length > MaxPendingBytes || _pendingFrames + 1 > MaxPendingFrames)
            {
                if (stateKey != null)
                {
                    if (_loggedDroppedSnapshots.Add(type))
                        Logger.Warn($"Dropped stale {type} snapshots for slow client {Ip}; critical events remain queued");
                    return EnqueueResult.DroppedSnapshot;
                }
                return EnqueueResult.Overflow;
            }

            var item = new QueuedFrame(frame, stateKey);
            LinkedListNode<QueuedFrame> node = _frames.AddLast(item);
            if (stateKey != null)
                _latestState[stateKey] = node;
            _pendingBytes += frame.Length;
            _pendingFrames++;
            Monitor.Pulse(_gate);
            return EnqueueResult.Queued;
        }
    }

    private bool EvictOldestSnapshot()
    {
        LinkedListNode<QueuedFrame> node = _frames.First;
        while (node != null && node.Value.StateKey == null)
            node = node.Next;
        if (node == null)
            return false;
        RemoveFrame(node);
        return true;
    }

    private void RemoveFrame(LinkedListNode<QueuedFrame> node)
    {
        _frames.Remove(node);
        if (node.Value.StateKey != null &&
            _latestState.TryGetValue(node.Value.StateKey, out LinkedListNode<QueuedFrame> latest) &&
            ReferenceEquals(latest, node))
            _latestState.Remove(node.Value.StateKey);
        _pendingBytes -= node.Value.Data.Length;
        _pendingFrames--;
    }

    // Called by the embedded Steam bridge too. The guest stream has no sender prefix.
    internal static string PeriodicKey(NetworkType type, byte[] payload, bool fromServer)
    {
        if (type == NetworkType.Projectile)
        {
            if (payload.Length == 0 || payload[0] != (byte)ShotKind.Frame) return null;
            var shot = ProjectilePacket.Decode(payload);
            return shot == null ? null : "shot/" + shot.Version + "/" + shot.Id;
        }
        if (type == NetworkType.Position)
            return fromServer ? GetStateKey(type, payload) : payload.Length == 8 ? "position" : null;
        if (type == NetworkType.BossState && fromServer)
            return GetBossSnapshotKey(payload);
        if (type != NetworkType.PlayerAudio || payload.Length < 2)
            return null;
        int start = fromServer ? payload[0] + 1 : 0;
        if (start >= payload.Length || payload[start] != payload.Length - start - 1)
            return null;
        string text = Encoding.UTF8.GetString(payload, start + 1, payload[start]);
        if (!text.StartsWith(Protocol.CommonEnemyAudioPrefix, StringComparison.Ordinal))
            return null;
        var parts = text.Substring(Protocol.CommonEnemyAudioPrefix.Length).Split('/');
        if (parts.Length < 4 || !((parts[2] == "motion" && parts.Length >= 11) ||
            (parts.Length == 5 && (parts[2] == Protocol.ExpositoPoseMessage ||
                parts[2] == Protocol.BurntFacePoseMessage || parts[2] == Protocol.ThreeAnguishesPoseMessage))))
            return null;
        string sender = fromServer ? Encoding.UTF8.GetString(payload, 1, payload[0]) : "";
        return "motion/" + sender + "/" + string.Join("/", parts, 0, 4);
    }

    private static string GetStateKey(NetworkType type, byte[] payload)
    {
        if (type == NetworkType.Projectile)
            return PeriodicKey(type, payload, true);
        if (type == NetworkType.PlayerAudio)
            return GetEnemySnapshotKey(payload);
        if (type == NetworkType.BossState)
            return GetBossSnapshotKey(payload);
        if (type != NetworkType.Position && type != NetworkType.Animation &&
            type != NetworkType.Direction && type != NetworkType.PlayerVitals &&
            type != NetworkType.PlayerNameColor)
            return null;

        if (payload.Length < 2)
            return null;
        int nameLength = payload[0];
        if (nameLength == 0 || nameLength > payload.Length - 1)
            return null;

        int valueLength = payload.Length - nameLength - 1;
        bool validLength =
            // Position packets with an attached animation represent transitions and stay FIFO.
            (type == NetworkType.Position && valueLength == 8) ||
            (type == NetworkType.Animation && valueLength == 1) ||
            (type == NetworkType.Direction && valueLength == 4) ||
            (type == NetworkType.PlayerVitals && valueLength == 2) ||
            (type == NetworkType.PlayerNameColor && valueLength == 1);
        if (!validLength)
            return null;

        string name = Encoding.UTF8.GetString(payload, 1, nameLength);
        return name.Length == 0 ? null : ((byte)type).ToString() + ":" + name;
    }

    private static string GetBossSnapshotKey(byte[] payload)
    {
        int position = 0;
        for (int field = 0; field < 3; field++)
        {
            if (position == payload.Length)
                return null;
            int length = payload[position++];
            if (length == 0 || length > payload.Length - position)
                return null;
            position += length;
        }

        return payload.Length - position >= Protocol.BossPoseBytes
            ? "boss-state/" + Convert.ToBase64String(payload, 0, position)
            : null;
    }

    private static string GetEnemySnapshotKey(byte[] payload)
    {
        if (payload.Length < 3)
            return null;
        int nameLength = payload[0], messageHeader = nameLength + 1;
        if (nameLength == 0 || messageHeader >= payload.Length || payload[messageHeader] != payload.Length - messageHeader - 1)
            return null;

        string message = Encoding.UTF8.GetString(payload, messageHeader + 1, payload[messageHeader]);
        if (message.StartsWith(Protocol.RoomEnemyAudioPrefix, StringComparison.Ordinal))
        {
            string[] audio = message.Substring(Protocol.RoomEnemyAudioPrefix.Length).Split('/');
            if (audio.Length != 10 || audio[1] != Protocol.EnemyAudioRefresh)
                return null;
            string emitter = Encoding.UTF8.GetString(payload, 1, nameLength);
            return "enemy-audio/" + emitter + "/" + audio[0] + "/" + audio[2];
        }
        if (!message.StartsWith(Protocol.CommonEnemyAudioPrefix, StringComparison.Ordinal))
            return null;
        string[] parts = message.Substring(Protocol.CommonEnemyAudioPrefix.Length).Split('/');
        if (parts.Length < 4 ||
            !((parts[2] == "motion" && (parts.Length == 12 || parts.Length == 13 || parts.Length == 15 || parts.Length == 16)) ||
              (parts[2] == Protocol.ExpositoPoseMessage && parts.Length == 5) ||
              (parts[2] == Protocol.BurntFacePoseMessage && parts.Length == 5) ||
              (parts[2] == Protocol.ThreeAnguishesPoseMessage && parts.Length == 5) ||
              (parts[2] == "death-frame" && parts.Length == 11)))
            return null;

        string sender = Encoding.UTF8.GetString(payload, 1, nameLength);
        return "enemy/" + sender + "/" + string.Join("/", parts, 0, 4);
    }

    private void SendLoop()
    {
        while (true)
        {
            QueuedFrame item;
            lock (_gate)
            {
                while (_frames.Count == 0 && !_stopping)
                    Monitor.Wait(_gate);
                if (_stopping)
                    return;

                LinkedListNode<QueuedFrame> node = _frames.First;
                item = node.Value;
                RemoveFrame(node);
                // Count the in-flight write against the same per-client byte limit.
                _pendingBytes += item.Data.Length;
                _pendingFrames++;
            }

            try
            {
                NetworkStream stream = _client.GetStream();
                stream.Write(item.Data, 0, item.Data.Length);
            }
            catch (Exception exception)
            {
                bool report;
                lock (_gate)
                    report = !_stopping;
                if (report)
                    _onFailure(this, exception);
                return;
            }
            finally
            {
                lock (_gate)
                    {
                    _pendingBytes = Math.Max(0, _pendingBytes - item.Data.Length);
                        _pendingFrames = Math.Max(0, _pendingFrames - 1);
                    }
            }
        }
    }

    public void Stop(bool disconnectClient)
    {
        lock (_gate)
        {
            _stopping = true;
            _frames.Clear();
            _latestState.Clear();
            _pendingBytes = 0;
            _pendingFrames = 0;
            Monitor.PulseAll(_gate);
        }

        if (disconnectClient)
        {
            try { _client.Close(); }
            catch { }
        }
    }

    private sealed class QueuedFrame
    {
        public byte[] Data { get; }
        public string StateKey { get; }

        public QueuedFrame(byte[] data, string stateKey)
        {
            Data = data;
            StateKey = stateKey;
        }
    }
}
