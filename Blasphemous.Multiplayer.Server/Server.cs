using Blasphemous.Multiplayer.Common;
using Blasphemous.Multiplayer.Common.Enums;
using Blasphemous.Multiplayer.Server.Models;
using SimpleTCP;
using System.Collections;
using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;

namespace Blasphemous.Multiplayer.Server;

public partial class Server
{
    private readonly int _maxPlayers;
    private readonly string _password;
    private readonly bool _loopbackOnly;

    private SimpleTcpServer server;
    private Dictionary<string, PlayerInfo> connectedPlayers;
    private PlayerInfo sessionHost;
    private readonly object _messageLock = new();
    private readonly Dictionary<string, List<byte>> _incomingFrames = new();
    private readonly Dictionary<string, ClientSendQueue> _outboundQueues = new();
    private readonly Dictionary<string, byte[]> _guiltFragments = new();
    private readonly HashSet<NetworkType> _loggedReceiveErrors = new();
    private int _enemyRoomVersion;
    private static readonly FieldInfo SimpleTcpListenersField =
        typeof(SimpleTcpServer).GetField("_listeners", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly PropertyInfo SimpleTcpConnectedClientsProperty = GetSimpleTcpConnectedClientsProperty();

    public Server(int maxPlayers, string password)
        : this(maxPlayers, password, false)
    {
    }

    public Server(int maxPlayers, string password, bool loopbackOnly)
    {
        _maxPlayers = maxPlayers;
        _password = password;
        _loopbackOnly = loopbackOnly;
    }

    public Dictionary<string, PlayerInfo> getPlayers()
    {
        return connectedPlayers;
    }

    public bool DelayDisabled
    {
        get => server != null && server.DelayDisabled;
        set
        {
            if (server != null)
                server.DelayDisabled = value;
        }
    }

    public bool Start(int port)
    {
        if (SimpleTcpListenersField == null || SimpleTcpConnectedClientsProperty == null)
        {
            Logger.Error("SimpleTCP connection internals are unavailable; refusing to start without isolated client sends");
            return false;
        }

        connectedPlayers = new Dictionary<string, PlayerInfo>();
        sessionHost = null;
        _incomingFrames.Clear();
        _outboundQueues.Clear();
        _loggedReceiveErrors.Clear();
        try
        {
            server = new SimpleTcpServer();
            server.ClientConnected += clientConnected;
            server.ClientDisconnected += clientDisconnected;
            server.DataReceived += Receive;
            if (_loopbackOnly)
                server.Start(System.Net.IPAddress.Loopback, port);
            else
                server.Start(port);
            server.DelayDisabled = true;
        }
        catch (System.Net.Sockets.SocketException)
        {
            return false;
        }

        return true;
    }

    public void Stop()
    {
        ClientSendQueue[] queues;
        lock (_messageLock)
        {
            queues = new ClientSendQueue[_outboundQueues.Count];
            _outboundQueues.Values.CopyTo(queues, 0);
            _outboundQueues.Clear();
        }
        foreach (ClientSendQueue queue in queues)
            queue.Stop(false);

        if (server != null)
        {
            server.Stop();
            server = null;
        }
        lock (_messageLock)
        {
            connectedPlayers?.Clear();
            _incomingFrames.Clear();
            _loggedReceiveErrors.Clear();
            Core.Reset();
        }
    }

    private void Send(string ip, byte[] data, NetworkType dataType)
    {
        if (data == null || data.Length == 0)
            return;

        // The frame header stores the payload length in 16 bits.
        if (data.Length > ushort.MaxValue)
        {
            Logger.Error($"Dropped {dataType} for {ip}: payload of {data.Length} bytes exceeds the frame limit");
            return;
        }

        byte[] frame = new byte[data.Length + 3];
        byte[] length = BitConverter.GetBytes((ushort)data.Length);
        frame[0] = length[0];
        frame[1] = length[1];
        frame[2] = (byte)dataType;
        Buffer.BlockCopy(data, 0, frame, 3, data.Length);

        ClientSendQueue queue;
        lock (_messageLock)
        {
            if (!_outboundQueues.TryGetValue(ip, out queue))
            {
                Logger.Warn("No isolated send queue for " + ip + "; packet was not sent");
                return;
            }
        }

        EnqueueResult result = queue.Enqueue(dataType, data, frame);
        if (result == EnqueueResult.Overflow)
        {
            Logger.Error($"Outbound queue for {ip} exceeded its limit on critical {dataType}; disconnecting only this client");
            queue.Stop(true);
        }
        else if (result == EnqueueResult.Stopped)
        {
            Logger.Warn("Outbound queue for " + ip + " is stopping; packet was not sent");
        }
    }

    // Data should be formatted as length length type data
    private void Receive(object sender, DataReceivedEventArgs e)
    {
        lock (_messageLock)
        {
            if (!_incomingFrames.TryGetValue(e.ip, out List<byte> stream))
            {
                stream = new List<byte>();
                _incomingFrames.Add(e.ip, stream);
            }
            stream.AddRange(e.data);

            int startIdx = 0;
            while (stream.Count - startIdx >= 3)
            {
                int length = stream[startIdx] | (stream[startIdx + 1] << 8);
                if (stream.Count - startIdx < 3 + length)
                    break;

                NetworkType type = (NetworkType)stream[startIdx + 2];
                byte[] messageData = new byte[length];
                stream.CopyTo(startIdx + 3, messageData, 0, length);
                startIdx += 3 + length;
                try
                {
                    processDataReceived(type, messageData);
                }
                catch (Exception exception)
                {
                    // A malformed frame must not stop later frames or terminate the relay.
                    if (_loggedReceiveErrors.Add(type))
                        Logger.Error($"Failed to process {type} from {e.ip}: {exception}");
                }
            }
            if (startIdx != 0)
                stream.RemoveRange(0, startIdx);
        }

        // Determines which received function to call based on the type
        void processDataReceived(NetworkType type, byte[] data)
        {
            // Only Intro is valid before the connection has been accepted.
            if (type != NetworkType.Intro && !connectedPlayers.ContainsKey(e.ip))
                return;

            switch (type)
            {
                case NetworkType.PositionSeed:
                case NetworkType.Position:      ReceivePosition(e.ip, data, type); break;
                case NetworkType.Animation:     ReceiveAnimation(e.ip, data); break;
                case NetworkType.Direction:     ReceiveDirection(e.ip, data); break;
                case NetworkType.EnterScene:    receivePlayerEnterScene(e.ip, data); break;
                case NetworkType.LeaveScene:    receivePlayerLeaveScene(e.ip, data); break;
                case NetworkType.Skin:          receivePlayerSkin(e.ip, data); break;
                case NetworkType.Team:          receivePlayerTeam(e.ip, data); break;
                case NetworkType.Intro:         receivePlayerIntro(e.ip, data); break;
                case NetworkType.Progress:      receivePlayerProgress(e.ip, data); break;
                case NetworkType.Attack:        receivePlayerAttack(e.ip, data); break;
                case NetworkType.Effect:        receivePlayerEffect(e.ip, data); break;
                case NetworkType.Ping:          ReceivePing(e.ip, data); break;
                case NetworkType.BossDamage:    receivePlayerBossDamage(e.ip, data); break;
                // Fight start is also the late-join authorization/snapshot. A guest
                // may still be transitioning into the room when the host responds.
                case NetworkType.BossFightStart: receivePlayerBossMessageAllTeam(e.ip, data, NetworkType.BossFightStart); break;
                case NetworkType.BossIntroStart: receivePlayerBossMessage(e.ip, data, NetworkType.BossIntroStart); break;
                case NetworkType.PlayerAudio:   receivePlayerBossMessage(e.ip, data, NetworkType.PlayerAudio); break;
                case NetworkType.ElevatorState: ReceiveElevatorState(e.ip, data); break;
                case NetworkType.UniversalWorldState: ReceiveUniversalWorldState(e.ip, data); break;
                case NetworkType.ElevatorTransfer: ReceiveElevatorTransfer(e.ip, data); break;
                case NetworkType.MapMark: ReceiveMapMark(e.ip, data); break;
                case NetworkType.MapMarkRestore: RestoreMapMark(e.ip, data); break;
                case NetworkType.GuiltFragments: ReceiveGuiltFragments(e.ip, data); break;
                case NetworkType.WorldBaseline: ReceiveWorldBaseline(e.ip, data); break;
                case NetworkType.ProximityActivation: receivePlayerProximityActivation(e.ip, data); break;
                case NetworkType.ElderAction: receivePlayerBossMessage(e.ip, data, NetworkType.ElderAction); break;
                case NetworkType.BossChoreography: ReceiveBossChoreography(e.ip, data); break;
                case NetworkType.BossState:     receivePlayerBossMessage(e.ip, data, NetworkType.BossState); break;
                case NetworkType.BossFightRequest: receivePlayerBossRequest(e.ip, data); break;
                case NetworkType.BossFightDenied: receivePlayerBossMessageAllTeam(e.ip, data, NetworkType.BossFightDenied); break;
                case NetworkType.Projectile: RelayProjectile(e.ip, data); break;
                case NetworkType.BossReadiness: RelayBossReadiness(e.ip, data); break;
                case NetworkType.BossBlockStart: receivePlayerBossMessage(e.ip, data, NetworkType.BossBlockStart); break;
                case NetworkType.BossPlayerDamage: receivePlayerBossPlayerDamage(e.ip, data); break;
                case NetworkType.WorldReset: receivePlayerWorldReset(e.ip, data); break;
                case NetworkType.BreakableState: receivePlayerBreakable(e.ip, data); break;
                case NetworkType.PlayerVitals: ReceivePlayerVitals(e.ip, data); break;
                case NetworkType.PlayerNameColor: ReceiveNameColor(e.ip, data); break;
                case NetworkType.PlayerMapCell: ReceiveMapCell(e.ip, data); break;
                case NetworkType.PartyLifeState: receivePlayerCoopState(e.ip, data, NetworkType.PartyLifeState); break;
                default:
                    Logger.Error($"Data type '{type}' is not valid"); break;
            }
        }
    }

#if NET8_0
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2065",
        Justification = "linker.xml preserves SimpleTCP.Server.ServerListener.ConnectedClients for this reflection lookup")]
#endif
    private static PropertyInfo GetSimpleTcpConnectedClientsProperty()
    {
        FieldInfo listeners = typeof(SimpleTcpServer).GetField("_listeners", BindingFlags.Instance | BindingFlags.NonPublic);
        if (listeners == null || !listeners.FieldType.IsGenericType)
            return null;

        Type[] arguments = listeners.FieldType.GetGenericArguments();
        return arguments.Length == 1
            ? arguments[0].GetProperty("ConnectedClients", BindingFlags.Instance | BindingFlags.Public)
            : null;
    }

    private TcpClient FindTcpClient(string ip)
    {
        try
        {
            object listeners = SimpleTcpListenersField.GetValue(server);
            if (!(listeners is IEnumerable listenerList))
                return null;

            foreach (object listener in listenerList)
            {
                object clients = SimpleTcpConnectedClientsProperty.GetValue(listener, null);
                if (!(clients is IEnumerable clientList))
                    continue;

                foreach (object candidate in clientList)
                {
                    if (candidate is TcpClient client &&
                        client.Client != null &&
                        client.Client.RemoteEndPoint != null &&
                        client.Client.RemoteEndPoint.ToString() == ip)
                        return client;
                }
            }
        }
        catch (Exception exception)
        {
            Logger.Error("Couldn't inspect SimpleTCP clients: " + exception.Message);
        }

        return null;
    }

    private void HandleOutboundQueueFailure(ClientSendQueue queue, Exception exception)
    {
        Logger.Error($"Send to {queue.Ip} failed: {exception.Message}; disconnecting only this client");
        queue.Stop(true);
        lock (_messageLock)
        {
            // A failed write may close the socket without a disconnect callback.
            // A late failure from a replaced queue must not evict its replacement.
            if (!_outboundQueues.TryGetValue(queue.Ip, out ClientSendQueue current) || !ReferenceEquals(current, queue))
                return;
            RemoveDisconnectedClient(queue.Ip);
        }
    }

    private void clientConnected(object sender, ClientConnectionEventArgs e)
    {
        Logger.Info("Client connected at " + e.ip);

        TcpClient client = null;
        for (int attempt = 0; attempt < 10 && client == null; attempt++)
        {
            client = FindTcpClient(e.ip);
            if (client == null)
                Thread.Sleep(10);
        }
        if (client == null)
        {
            Logger.Error("Couldn't find the TCP socket for " + e.ip + "; no outbound queue could be created");
            return;
        }

        var queue = new ClientSendQueue(e.ip, client, HandleOutboundQueueFailure);
        lock (_messageLock)
        {
            if (server == null)
            {
                queue.Stop(false);
                return;
            }
            if (_outboundQueues.TryGetValue(e.ip, out ClientSendQueue previous))
                previous.Stop(false);
            _outboundQueues[e.ip] = queue;
        }
        queue.Start();
    }

    private void clientDisconnected(object sender, ClientConnectionEventArgs e)
    {
        Logger.Info("Client disconnected at " + e.ip);

        lock (_messageLock)
            RemoveDisconnectedClient(e.ip);
    }

    // Called under _messageLock. Duplicate disconnects skip gameplay cleanup.
    private void RemoveDisconnectedClient(string ip)
    {
        _incomingFrames.Remove(ip);
        if (_outboundQueues.TryGetValue(ip, out ClientSendQueue queue))
        {
            _outboundQueues.Remove(ip);
            queue.Stop(false);
        }
        if (!connectedPlayers.TryGetValue(ip, out PlayerInfo player))
            return;

        var team = Core.getTeamData(player.team);
        team.ReleaseBreakableReservations(ip);
        team.ReleaseElevatorTravels(ip);
        ReleaseRooftop(player.team, ip);
        ResolveElevatorCallPeer(team, ip, player.name);
        if (_guiltFragments.Remove(ip))
            RelayGuiltFragments(ip, player, new byte[] { 0, 0 });
        sendPlayerConnection(ip, false);
        connectedPlayers.Remove(ip);
        RefreshEnemyRoom(player.team, player.sceneName);
        Core.removeUnusedGameData(connectedPlayers);
    }

    private PlayerInfo getCurrentPlayer(string ip)
    {
        if (connectedPlayers.ContainsKey(ip))
            return connectedPlayers[ip];

        Logger.Warn("Data for " + ip + " has not been created yet!");
        return new PlayerInfo(string.Empty, 1);
    }

    private List<byte> addPlayerNameToData(string name)
    {
        byte[] nameBytes = Encoding.UTF8.GetBytes(name);

        List<byte> data = new List<byte>();
        data.Add((byte)nameBytes.Length);
        data.AddRange(nameBytes);
        return data;
    }

    private void ReceiveNameColor(string playerIp, byte[] data)
    {
        const byte colorCount = Protocol.PlayerColorCount;
        if (data.Length != 1 || data[0] >= colorCount)
            return;

        PlayerInfo player = getCurrentPlayer(playerIp);
        var occupied = new bool[colorCount];
        foreach (PlayerInfo peer in connectedPlayers.Values)
            if (peer != player && peer.nameColor < colorCount)
                occupied[peer.nameColor] = true;

        if (!occupied[data[0]])
            player.nameColor = data[0];
        else if (player.nameColor == byte.MaxValue)
        {
            for (byte color = 0; color < Protocol.SupremeColorIndex; color++)
            {
                if (occupied[color])
                    continue;
                player.nameColor = color;
                break;
            }
        }

        foreach (string ip in connectedPlayers.Keys)
            SendNameColor(ip, player);
    }

    private void SendNameColor(string destination, PlayerInfo player)
    {
        List<byte> packet = addPlayerNameToData(player.name);
        packet.Add(player.nameColor);
        Send(destination, packet.ToArray(), NetworkType.PlayerNameColor);
    }

    private void ReceivePlayerVitals(string playerIp, byte[] data)
    {
        if (data.Length != 2 || data[0] > 100 || data[1] >= Protocol.PlayerColorCount)
            return;

        PlayerInfo player = getCurrentPlayer(playerIp);
        player.healthPercent = data[0];

        foreach (var peer in connectedPlayers)
        {
            if (peer.Key != playerIp)
                SendPlayerVitals(peer.Key, player);
        }
    }

    private void SendPlayerVitals(string destination, PlayerInfo player)
    {
        if (!player.healthPercent.HasValue)
            return;

        List<byte> packet = addPlayerNameToData(player.name);
        packet.Add(player.healthPercent.Value);
        packet.Add(player.nameColor < 7 ? player.nameColor : (byte)0);
        Send(destination, packet.ToArray(), NetworkType.PlayerVitals);
    }

    private void ReceiveMapCell(string playerIp, byte[] data)
    {
        var player = getCurrentPlayer(playerIp);
        if (data.Length != 8 || player == null || player.sceneName.Length != 9)
            return;

        player.mapCellScene = player.sceneName;
        player.mapCell = data;
        foreach (string peer in connectedPlayers.Keys)
            if (peer != playerIp)
                SendMapCell(peer, player);
    }

    private void SendMapCell(string destination, PlayerInfo player)
    {
        if (player.mapCell == null)
            return;

        List<byte> packet = addPlayerNameToData(player.name);
        packet.AddRange(player.mapCell);
        Send(destination, packet.ToArray(), NetworkType.PlayerMapCell);
    }

    // Position

    private void SendPosition(string playerIp, byte? animation, NetworkType type)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        foreach (string ip in connectedPlayers.Keys)
        {
            if (playerIp != ip && current.isInSameScene(connectedPlayers[ip]))
            {
                // Send this player's updated position
                Send(ip, GetPositionPacket(current, animation), type);
            }
        }
    }

    private void ReceivePosition(string playerIp, byte[] data, NetworkType type)
    {
        if (data.Length != 8 && (data.Length != 9 || data[8] >= 240))
            return;

        float x = BitConverter.ToSingle(data, 0);
        float y = BitConverter.ToSingle(data, 4);
        if (float.IsNaN(x) || float.IsInfinity(x) || float.IsNaN(y) || float.IsInfinity(y))
            return;

        PlayerInfo current = getCurrentPlayer(playerIp);
        current.xPos = x;
        current.yPos = y;
        byte? animation = data.Length == 9 ? data[8] : (byte?)null;
        if (animation.HasValue)
            current.animation = animation.Value;

        SendPosition(playerIp, animation, type);
    }

    private byte[] GetPositionPacket(PlayerInfo player, byte? animation = null)
    {
        List<byte> bytes = addPlayerNameToData(player.name);
        bytes.AddRange(BitConverter.GetBytes(player.xPos));
        bytes.AddRange(BitConverter.GetBytes(player.yPos));
        if (animation.HasValue)
            bytes.Add(animation.Value);
        return bytes.ToArray();
    }

    // Animation

    private void SendAnimation(string playerIp)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        foreach (string ip in connectedPlayers.Keys)
        {
            if (playerIp != ip && current.isInSameScene(connectedPlayers[ip]))
            {
                // Send this player's updated animation
                Send(ip, GetAnimationPacket(current), NetworkType.Animation);
            }
        }
    }

    private void ReceiveAnimation(string playerIp, byte[] data)
    {
        if (data.Length < 1)
            return;

        PlayerInfo current = getCurrentPlayer(playerIp);
        current.animation = data[0];

        SendAnimation(playerIp);
    }

    private byte[] GetAnimationPacket(PlayerInfo player)
    {
        List<byte> bytes = addPlayerNameToData(player.name);
        bytes.Add(player.animation);
        return bytes.ToArray();
    }

    // Direction

    private void SendDirection(string playerIp)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        foreach (string ip in connectedPlayers.Keys)
        {
            if (playerIp != ip && current.isInSameScene(connectedPlayers[ip]))
            {
                // Send this player's updated direction
                Send(ip, GetDirectionPacket(current), NetworkType.Direction);
            }
        }
    }

    private void ReceiveDirection(string playerIp, byte[] data)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        current.facingDirection = data.Length > 0 && data[0] != 0;

        SendDirection(playerIp);
    }

    private byte[] GetDirectionPacket(PlayerInfo player)
    {
        List<byte> bytes = addPlayerNameToData(player.name);
        bytes.AddRange(BitConverter.GetBytes(player.facingDirection));
        return bytes.ToArray();
    }

    // Enter scene

    private void sendPlayerEnterScene(string playerIp) // Optimize these send functions to combine them together
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        foreach (string ip in connectedPlayers.Keys)
        {
            if (playerIp != ip)
            {
                // Send that this player has entered a new scene
                Send(ip, getScenePacket(current), NetworkType.EnterScene);

                if (current.isInSameScene(connectedPlayers[ip]))
                {
                    // If in same scene, also send position data to each one
                    if (!current.isWatchingOtherRoom)
                    {
                        Send(ip, GetPositionPacket(current), NetworkType.PositionSeed);
                        Send(ip, GetAnimationPacket(current), NetworkType.Animation);
                        Send(ip, GetDirectionPacket(current), NetworkType.Direction);
                        SendPlayerVitals(ip, current);
                    }

                    if (!connectedPlayers[ip].isWatchingOtherRoom)
                    {
                        Send(playerIp, GetPositionPacket(connectedPlayers[ip]), NetworkType.PositionSeed);
                        Send(playerIp, GetAnimationPacket(connectedPlayers[ip]), NetworkType.Animation);
                        Send(playerIp, GetDirectionPacket(connectedPlayers[ip]), NetworkType.Direction);
                        SendPlayerVitals(playerIp, connectedPlayers[ip]);
                    }
                }
            }
        }
    }

    private void receivePlayerEnterScene(string playerIp, byte[] data)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        string oldRoom = current.sceneName;
        Core.getTeamData(current.team).ReleaseBreakableReservations(playerIp);
        Core.getTeamData(current.team).ReleaseElevatorTravels(playerIp);
        string scene = Encoding.UTF8.GetString(data);
        current.isWatchingOtherRoom = scene.StartsWith(Protocol.SpectatorScenePrefix, StringComparison.Ordinal);
        current.sceneName = current.isWatchingOtherRoom ? scene.Substring(Protocol.SpectatorScenePrefix.Length) : scene;
        if (oldRoom != current.sceneName || current.isWatchingOtherRoom)
            ReleaseRooftop(current.team, playerIp);
        if (oldRoom != current.sceneName || current.isWatchingOtherRoom)
            current.EnemyAudioLoops.Clear();
        if (current.sceneName.Length == 9 && current.sceneName != current.mapCellScene)
            current.mapCell = null;

        sendPlayerEnterScene(playerIp);
        if (oldRoom != current.sceneName)
            RefreshEnemyRoom(current.team, oldRoom);
        RefreshEnemyRoom(current.team, current.sceneName, playerIp);
        SendEnemyAudioSnapshot(playerIp, current);
        sendBreakableSnapshot(playerIp, current);
        var team = Core.getTeamData(current.team);
        if (team.Rooftop.Revision != 0 && UniversalWorldSync.RooftopCabin(current.sceneName) != ElevatorState.Unknown)
            SendRooftop(playerIp, team.Rooftop);
        var call = team.ShaftCall;
        if (call != null && !string.IsNullOrEmpty(current.sceneName) &&
            !ElevatorState.IsInRoom(call.Destination, current.sceneName) &&
            !ElevatorState.IsInRoom(ElevatorState.PairedCabin(call.Destination), current.sceneName))
            ResolveElevatorCallPeer(team, playerIp, current.name);
        foreach (var state in team.ElevatorStates)
            if (ElevatorState.IsInRoom(state.Key, current.sceneName) && !team.ElevatorTravels.ContainsKey(state.Key))
                Send(playerIp, new[] { state.Key, (byte)ElevatorUpdate.Snapshot, state.Value }, NetworkType.ElevatorState);
        if (team.SettledShaftDestination is byte destination &&
            !team.ElevatorTravels.ContainsKey(destination) &&
            !team.ElevatorTravels.ContainsKey(ElevatorState.PairedCabin(destination)) &&
            (ElevatorState.IsInRoom(destination, current.sceneName) ||
             ElevatorState.IsInRoom(ElevatorState.PairedCabin(destination), current.sceneName)))
            Send(playerIp, new[] { destination, (byte)ElevatorUpdate.ShaftSettled, (byte)0 }, NetworkType.ElevatorState);
    }

    private void ReceiveElevatorState(string playerIp, byte[] data)
    {
        PlayerInfo player = getCurrentPlayer(playerIp);
        if (player == null || data.Length != 3 || !ElevatorState.IsInRoom(data[0], player.sceneName) ||
            !ElevatorState.IsValidState(data[0], data[2]))
            return;

        byte index = data[0];
        if (ElevatorState.IsMultiFloor(index) || ElevatorState.IsRooftopMainLever(index))
            return;
        if (player.isWatchingOtherRoom && ElevatorState.ShaftCabin(player.sceneName) == ElevatorState.Unknown)
            return;

        var update = (ElevatorUpdate)data[1];
        var team = Core.getTeamData(player.team);
        var states = team.ElevatorStates;
        if (update == ElevatorUpdate.Initial)
        {
            if ((ElevatorState.IsGate(index) || ElevatorState.SyncLeverAvailability(index)) &&
                states.TryGetValue(index, out byte existing))
            {
                if (existing != data[2])
                    Send(playerIp, new[] { index, (byte)ElevatorUpdate.Snapshot, existing }, NetworkType.ElevatorState);
                return;
            }
            bool canSeed = player == sessionHost ||
                (ElevatorState.ShaftCabin(player.sceneName) == ElevatorState.Unknown &&
                 (sessionHost == null || !player.isInSameScene(sessionHost)));
            if (canSeed && !states.ContainsKey(index) && !team.ElevatorTravels.ContainsKey(index))
            {
                states.Add(index, data[2]);
                NotifyElevatorPeers(playerIp, player, new[] { index, (byte)ElevatorUpdate.Snapshot, data[2] });
            }
            return;
        }
        if (update == ElevatorUpdate.Departed)
        {
            if (!ElevatorState.IsControl(index) && !team.ElevatorTravels.ContainsKey(index))
            {
                team.ElevatorTravels[index] = playerIp;
                // New cabin messages include their destination, even if the pilot leaves.
                if (!ElevatorState.NeedsShaftArrivalFix(index))
                    states[index] = data[2];
                NotifyElevatorPeers(playerIp, player, data);
            }
            return;
        }
        if (update != ElevatorUpdate.Changed)
            return;

        if (ElevatorState.IsControl(index))
        {
            if ((ElevatorState.IsGate(index) || ElevatorState.SyncLeverAvailability(index)) &&
                states.TryGetValue(index, out byte previous) && previous == data[2])
                return;
            if (ElevatorState.IsGate(index) &&
                team.ElevatorTravels.TryGetValue(ElevatorState.GateCabin(index), out string pilot) && pilot != playerIp)
                return;
        }
        else
        {
            if (team.ShaftCall != null && ElevatorState.PairedCabin(index) != ElevatorState.Unknown)
                return;
            bool hasRider = team.ElevatorTravels.TryGetValue(index, out string rider);
            if (hasRider ? rider != playerIp : !ElevatorState.NeedsShaftArrivalFix(index))
                return;
            team.ElevatorTravels.Remove(index);
        }
        states[index] = data[2];
        NotifyElevatorPeers(playerIp, player, data);
    }

    private void NotifyElevatorPeers(string playerIp, PlayerInfo source, byte[] data)
    {
        foreach (var peer in connectedPlayers)
            if (peer.Key != playerIp && source.team == peer.Value.team && source.isInSameScene(peer.Value))
                Send(peer.Key, data, NetworkType.ElevatorState);
    }

    private void ReceiveElevatorCall(string playerIp, PlayerInfo player, string command, Guid id)
    {
        byte cabin = ElevatorState.ShaftCabin(player.sceneName);
        byte pair = ElevatorState.PairedCabin(cabin);
        if (pair == ElevatorState.Unknown)
            return;

        var team = Core.getTeamData(player.team);
        var call = team.ShaftCall;
        if (command == "cabin-call")
        {
            if (call != null || team.ElevatorTravels.ContainsKey(cabin) || team.ElevatorTravels.ContainsKey(pair))
            {
                SendElevatorCall(playerIp, player.name, player.sceneName, "cabin-call-cancel", id);
                return;
            }

            call = new TeamInfo.ElevatorCall { Id = id, Caller = playerIp, Destination = cabin };
            team.ShaftCall = call;
            team.ElevatorTravels[cabin] = playerIp;
            team.ElevatorTravels[pair] = playerIp;
            NotifyElevatorPeers(playerIp, player, new[] { cabin, (byte)ElevatorUpdate.Departed, (byte)0 });
            string sourceRoom = ElevatorState.Room(pair);
            foreach (var peer in connectedPlayers)
            {
                if (peer.Value.team != player.team || peer.Value.sceneName != sourceRoom)
                    continue;
                call.WaitingFor.Add(peer.Key);
                SendElevatorCall(peer.Key, player.name, player.sceneName, command, id);
            }
            Logger.Info($"[Elevator] call {id:N} routed {player.sceneName} -> {sourceRoom} peers={call.WaitingFor.Count}");
            if (call.WaitingFor.Count == 0)
                MarkElevatorCallReady(team, call, player.name);
            return;
        }

        if (call == null || call.Id != id)
            return;
        if (command == "cabin-call-ready")
            ResolveElevatorCallPeer(team, playerIp, player.name);
        else if (command == "cabin-call-cancel" && call.Caller == playerIp)
        {
            team.ClearElevatorCall();
            foreach (var peer in connectedPlayers)
                if (peer.Value.team == player.team && ElevatorState.IsInRoom(pair, peer.Value.sceneName))
                    SendElevatorCall(peer.Key, player.name, player.sceneName, command, id);
        }
    }

    private void ResolveElevatorCallPeer(TeamInfo team, string playerIp, string name)
    {
        var call = team.ShaftCall;
        if (call != null && call.WaitingFor.Remove(playerIp) && call.WaitingFor.Count == 0)
            MarkElevatorCallReady(team, call, name);
    }

    private void MarkElevatorCallReady(TeamInfo team, TeamInfo.ElevatorCall call, string name)
    {
        call.SourceReady = true;
        byte origin = ElevatorState.PairedCabin(call.Destination);
        team.ElevatorStates[origin] = ElevatorState.ConnectionFloor(origin);
        SendElevatorCall(call.Caller, name, ElevatorState.Room(origin), "cabin-call-ready", call.Id);
    }

    private void SendElevatorCall(string playerIp, string name, string room, string command, Guid id)
    {
        var packet = addPlayerNameToData(name);
        byte[] message = Encoding.UTF8.GetBytes(ElevatorState.MotionPrefix + room + "/" + command + "/" + id.ToString("N"));
        packet.Add((byte)message.Length);
        packet.AddRange(message);
        Send(playerIp, packet.ToArray(), NetworkType.PlayerAudio);
    }

    private void ReceiveElevatorTransfer(string playerIp, byte[] data)
    {
        var pilot = getCurrentPlayer(playerIp);
        if (pilot == null || data.Length != 18 || data[1] > 1)
            return;
        byte destination = ElevatorState.PairedCabin(data[0]);
        if (!ElevatorState.IsInRoom(destination, pilot.sceneName) ||
            data[1] != 1 - ElevatorState.ConnectionFloor(destination))
            return;

        var team = Core.getTeamData(pilot.team);
        if (team.ElevatorTravels.TryGetValue(destination, out string destinationOwner) && destinationOwner != playerIp)
            return;
        var call = team.ShaftCall;
        if (call != null)
        {
            var token = new byte[16];
            Array.Copy(data, 2, token, 0, token.Length);
            if (call.Caller != playerIp || call.Destination != destination || !call.SourceReady || call.Id != new Guid(token))
                return;
            team.ClearElevatorCall();
        }

        team.ElevatorTravels.Remove(destination);
        team.ElevatorStates[destination] = data[1];
        team.SettledShaftDestination = destination;
        NotifyElevatorPeers(playerIp, pilot, new[] { destination, (byte)ElevatorUpdate.Changed, data[1] });
        byte source = data[0];
        // Any completed cross-room leg leaves the other half of the shaft at its connecting end.
        if (!team.ElevatorTravels.TryGetValue(source, out string sourceOwner) || sourceOwner == playerIp)
        {
            team.ElevatorTravels.Remove(source);
            team.ElevatorStates[source] = ElevatorState.ConnectionFloor(source);
            foreach (var peer in connectedPlayers)
                if (peer.Key != playerIp && peer.Value.team == pilot.team && ElevatorState.IsInRoom(source, peer.Value.sceneName))
                    Send(peer.Key, new[] { source, (byte)ElevatorUpdate.Changed, team.ElevatorStates[source] }, NetworkType.ElevatorState);
        }

        var packet = addPlayerNameToData(pilot.name);
        packet.AddRange(data);
        foreach (var peer in connectedPlayers)
            if (peer.Key != playerIp && peer.Value.team == pilot.team &&
                (ElevatorState.IsInRoom(data[0], peer.Value.sceneName) ||
                 ElevatorState.IsInRoom(destination, peer.Value.sceneName) || string.IsNullOrEmpty(peer.Value.sceneName)))
                Send(peer.Key, packet.ToArray(), NetworkType.ElevatorTransfer);
    }

    private void ReceiveMapMark(string playerIp, byte[] data)
    {
        var player = getCurrentPlayer(playerIp);
        if (player != null)
            StoreMapMark(playerIp, player, player.name, data, 0);
    }

    private void RestoreMapMark(string playerIp, byte[] data)
    {
        var host = getCurrentPlayer(playerIp);
        if (host == null || host != sessionHost || data.Length < 2 || data[0] == 0 || data[0] >= data.Length - 1)
            return;
        StoreMapMark(playerIp, host, Encoding.UTF8.GetString(data, 1, data[0]), data, data[0] + 1);
    }

    private void StoreMapMark(string playerIp, PlayerInfo player, string owner, byte[] data, int offset)
    {
        if (string.IsNullOrEmpty(player.sceneName) ||
            !MapMark.TryRead(data, offset, out string map, out long cell, out byte type))
            return;

        var marks = Core.getTeamData(player.team).MapMarks;
        if (!marks.TryGetValue(map, out var owners))
        {
            if (type == MapMark.Removed)
                return;
            owners = new Dictionary<string, Dictionary<long, byte>>();
            marks.Add(map, owners);
        }
        if (!owners.TryGetValue(owner, out var owned))
        {
            if (type == MapMark.Removed)
                return;
            owned = new Dictionary<long, byte>();
            owners.Add(owner, owned);
        }
        if (type == MapMark.Removed)
            owned.Remove(cell);
        else
            owned[cell] = type;

        var packet = addPlayerNameToData(owner);
        packet.AddRange(MapMark.Pack(map, cell, type));
        foreach (var peer in connectedPlayers)
            if (peer.Key != playerIp && peer.Value.team == player.team)
                Send(peer.Key, packet.ToArray(), NetworkType.MapMark);
    }

    private void SendMapMarks(string playerIp, PlayerInfo player)
    {
        foreach (var map in Core.getTeamData(player.team).MapMarks)
            foreach (var owner in map.Value)
                foreach (var mark in owner.Value)
                {
                    var packet = addPlayerNameToData(owner.Key);
                    packet.AddRange(MapMark.Pack(map.Key, mark.Key, mark.Value));
                    Send(playerIp, packet.ToArray(), NetworkType.MapMark);
                }
    }

    private void ReceiveWorldBaseline(string playerIp, byte[] data)
    {
        var player = getCurrentPlayer(playerIp);
        if (player == null || sessionHost == null || data.Length == 0)
            return;
        if (data.Length == 1 && data[0] == 0 && player != sessionHost)
        {
            foreach (var peer in connectedPlayers)
                if (peer.Value == sessionHost && peer.Value.team == player.team)
                {
                    var request = new List<byte> { 0 };
                    request.AddRange(addPlayerNameToData(player.name));
                    Send(peer.Key, request.ToArray(), NetworkType.WorldBaseline);
                    return;
                }
        }
        if (player != sessionHost || data[0] != 1 || data.Length < 2 || data[1] == 0 ||
            !Protocol.TryReadWorldBaselineChunk(data, data[1] + 2, out _, out _))
            return;
        string target = Encoding.UTF8.GetString(data, 2, data[1]);
        foreach (var peer in connectedPlayers)
            if (peer.Value != player && peer.Value.team == player.team && peer.Value.name == target)
            {
                var response = new byte[data.Length - data[1] - 1];
                response[0] = 1;
                Array.Copy(data, data[1] + 2, response, 1, response.Length - 1);
                Send(peer.Key, response, NetworkType.WorldBaseline);
                return;
            }
    }

    private void ReceiveGuiltFragments(string playerIp, byte[] data)
    {
        var player = getCurrentPlayer(playerIp);
        if (player == null || !GuiltFragmentState.HasValidHeader(data, 0))
            return;
        if (data[1] == 0)
            _guiltFragments.Remove(playerIp);
        else
            _guiltFragments[playerIp] = data;
        RelayGuiltFragments(playerIp, player, data);
    }

    private void RelayGuiltFragments(string playerIp, PlayerInfo player, byte[] data)
    {
        foreach (var peer in connectedPlayers)
            if (peer.Key != playerIp && peer.Value.team == player.team)
                SendGuiltFragments(peer.Key, player.name, data);
    }

    private void SendGuiltFragments(string playerIp, string owner, byte[] data)
    {
        var packet = addPlayerNameToData(owner);
        packet.AddRange(data);
        Send(playerIp, packet.ToArray(), NetworkType.GuiltFragments);
    }

    private byte[] getScenePacket(PlayerInfo player)
    {
        List<byte> bytes = addPlayerNameToData(player.name);
        string scene = player.isWatchingOtherRoom ? Protocol.SpectatorScenePrefix + player.sceneName : player.sceneName;
        bytes.AddRange(Encoding.UTF8.GetBytes(scene));
        return bytes.ToArray();
    }

    // Leave scene

    private void sendPlayerLeaveScene(string playerIp)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        current.xPos = 0;
        current.yPos = 0;
        current.animation = 0;
        current.facingDirection = false;

        foreach (string ip in connectedPlayers.Keys)
        {
            if (playerIp != ip)
            {
                // Send that this player has left their old scene
                Send(ip, Encoding.UTF8.GetBytes(current.name), NetworkType.LeaveScene);
            }
        }
    }

    private void receivePlayerLeaveScene(string playerIp, byte[] data)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        string oldRoom = current.sceneName;
        Core.getTeamData(current.team).ReleaseBreakableReservations(playerIp);
        Core.getTeamData(current.team).ReleaseElevatorTravels(playerIp);

        ReleaseRooftop(current.team, playerIp);
        sendPlayerLeaveScene(playerIp);
        current.sceneName = "";
        current.isWatchingOtherRoom = false;
        current.EnemyAudioLoops.Clear();
        RefreshEnemyRoom(current.team, oldRoom);
    }

    // Skin

    private void sendPlayerSkin(string playerIp)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        foreach (string ip in connectedPlayers.Keys)
        {
            if (playerIp != ip)
            {
                // Send this player's updated skin
                Send(ip, getSkinPacket(current), NetworkType.Skin);
            }
        }
    }

    private void receivePlayerSkin(string playerIp, byte[] data)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        current.skin = data;

        sendPlayerSkin(playerIp);
    }

    private byte[] getSkinPacket(PlayerInfo player)
    {
        List<byte> bytes = addPlayerNameToData(player.name);
        bytes.AddRange(player.skin);
        return bytes.ToArray();
    }

    // Team

    private void sendPlayerTeam(string playerIp)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        foreach (string ip in connectedPlayers.Keys)
        {
            if (playerIp != ip)
            {
                Send(ip, getTeamPacket(current), NetworkType.Team);
            }
        }

        // Send all of the server data to this player for them to merge
        Logger.Info("Sending all server data to " + playerIp);
        for (byte i = 0; i < TeamInfo.NUMBER_OF_PROGRESS_TYPES; i++)
        {
            Dictionary<string, byte> progressSet = Core.getTeamData(current.team).GetTeamProgressSet(i);
            foreach (string id in progressSet.Keys)
            {
                byte value = progressSet[id];
                if (i == 6 && id == "FLASK")
                {
                    Logger.Info("Send all server flask: " + value);
                    value -= Core.getTeamData(current.team).GetTeamProgressValue(6, "FLASKHEALTH");
                    Logger.Info("Send all send flask: " + value);
                }
                Send(playerIp, getProgressPacket("*", i, value, id), NetworkType.Progress);
            }
        }
    }

    private void receivePlayerTeam(string playerIp, byte[] data)
    {
        if (data.Length < 1)
            return;

        PlayerInfo current = getCurrentPlayer(playerIp);
        byte oldTeam = current.team;
        Core.getTeamData(current.team).ReleaseBreakableReservations(playerIp);
        Core.getTeamData(current.team).ReleaseElevatorTravels(playerIp);
        current.team = data[0];
        if (oldTeam != current.team)
        {
            ReleaseRooftop(oldTeam, playerIp);
            var rooftop = Core.getTeamData(current.team).Rooftop;
            if (rooftop.Revision != 0 && UniversalWorldSync.RooftopCabin(current.sceneName) != ElevatorState.Unknown)
                SendRooftop(playerIp, rooftop);
        }

        sendPlayerTeam(playerIp);
        if (oldTeam != current.team)
        {
            current.EnemyAudioLoops.Clear();
            RefreshEnemyRoom(oldTeam, current.sceneName);
            RefreshEnemyRoom(current.team, current.sceneName, playerIp);
            SendEnemyAudioSnapshot(playerIp, current);
        }
        SendMapMarks(playerIp, current);
        foreach (var fragments in _guiltFragments)
            if (fragments.Key != playerIp && connectedPlayers.TryGetValue(fragments.Key, out var owner) &&
                owner.team == current.team)
                SendGuiltFragments(playerIp, owner.name, fragments.Value);
        Core.removeUnusedGameData(connectedPlayers);
    }

    private byte[] getTeamPacket(PlayerInfo player)
    {
        List<byte> bytes = addPlayerNameToData(player.name);
        bytes.Add(player.team);
        return bytes.ToArray();
    }

    // Connection

    private void sendPlayerConnection(string playerIp, bool connected)
    {
        // Send message to all other connected ips
        PlayerInfo current = getCurrentPlayer(playerIp);
        foreach (string ip in connectedPlayers.Keys)
        {
            if (playerIp != ip)
            {
                Send(ip, getConnectionPacket(current, connected), NetworkType.Connection);
            }
        }
    }

    private byte[] getConnectionPacket(PlayerInfo player, bool connected)
    {
        List<byte> bytes = addPlayerNameToData(player.name);
        bytes.AddRange(BitConverter.GetBytes(connected));
        return bytes.ToArray();
    }

    // Intro

    private void sendPlayerIntro(string playerIp, RefusalType response)
    {
        Send(playerIp, getIntroPacket((byte)response), NetworkType.Intro);

        // Only send rest of data if successful connection
        if (response > 0)
            return;

        PlayerInfo current = getCurrentPlayer(playerIp);
        foreach (string ip in connectedPlayers.Keys)
        {
            if (playerIp != ip)
            {
                // Send all other connected players and their important data
                Send(playerIp, getConnectionPacket(connectedPlayers[ip], true), NetworkType.Connection);
                Send(playerIp, getSkinPacket(connectedPlayers[ip]), NetworkType.Skin);
                Send(playerIp, getTeamPacket(connectedPlayers[ip]), NetworkType.Team);
                SendNameColor(playerIp, connectedPlayers[ip]);
                SendPlayerVitals(playerIp, connectedPlayers[ip]);
                if (connectedPlayers[ip].sceneName != "")
                {
                    Send(playerIp, getScenePacket(connectedPlayers[ip]), NetworkType.EnterScene);
                    if (current.isInSameScene(connectedPlayers[ip]))
                    {
                        Send(playerIp, GetPositionPacket(connectedPlayers[ip]), NetworkType.PositionSeed);
                        Send(playerIp, GetAnimationPacket(connectedPlayers[ip]), NetworkType.Animation);
                        Send(playerIp, GetDirectionPacket(connectedPlayers[ip]), NetworkType.Direction);
                    }
                }
                SendMapCell(playerIp, connectedPlayers[ip]);
            }
        }
    }

    private static bool TryReadIntroString(byte[] data, ref int idx, out string value)
    {
        value = string.Empty;
        if (idx >= data.Length)
            return false;

        int length = data[idx];
        if (idx + 1 + length > data.Length)
            return false;

        value = Encoding.UTF8.GetString(data, idx + 1, length);
        idx += length + 1;
        return true;
    }

    private void receivePlayerIntro(string playerIp, byte[] data)
    {
        int idx = 0;
        if (data.Length < 1)
        {
            Logger.Warn("Player connection ignored: Empty intro packet");
            return;
        }

        byte protocol = data[idx++];
        if (protocol != Protocol.NetworkVersion)
        {
            Logger.Warn("Player connection rejected: Protocol version doesn't match");
            sendPlayerIntro(playerIp, RefusalType.Protocol);
            return;
        }

        if (!TryReadIntroString(data, ref idx, out string room) ||
            !TryReadIntroString(data, ref idx, out string name) ||
            !TryReadIntroString(data, ref idx, out string passwordText) ||
            idx >= data.Length)
        {
            Logger.Warn("Player connection ignored: Malformed intro packet");
            return;
        }
        if (name.Length == 0)
        {
            Logger.Warn("Player connection ignored: Empty player name");
            return;
        }

        string password = passwordText.Length == 0 ? null : passwordText;
        // Check credentials before revealing whether the room is full or the name is taken.
        if (!string.IsNullOrEmpty(_password) && password != _password)
        {
            Logger.Warn("Player connection rejected: Incorrect password");
            sendPlayerIntro(playerIp, RefusalType.Password);
            return;
        }

        if (connectedPlayers.Count >= _maxPlayers)
        {
            Logger.Warn("Player connection rejected: Player limit reached");
            sendPlayerIntro(playerIp, RefusalType.PlayerLimit);
            return;
        }

        if (connectedPlayers.ContainsKey(playerIp))
        {
            Logger.Warn("Player connection rejected: Duplicate ip address");
            sendPlayerIntro(playerIp, RefusalType.DuplicateIp);
            return;
        }

        foreach (PlayerInfo player in connectedPlayers.Values)
        {
            if (player.name == name)
            {
                Logger.Warn("Player connection rejected: Duplicate name");
                sendPlayerIntro(playerIp, RefusalType.DuplicateName);
                return;
            }
        }

        byte team = data[idx];

        Logger.Info("Player connection accepted");
        PlayerInfo newPlayer = new PlayerInfo(name, team);
        connectedPlayers.Add(playerIp, newPlayer);
        if (_loopbackOnly && sessionHost == null)
            sessionHost = newPlayer;
        sendPlayerConnection(playerIp, true);
        sendPlayerIntro(playerIp, RefusalType.Accepted);
    }

    private byte[] getIntroPacket(byte response)
    {
        return new byte[] { response };
    }

    // Progress

    private void sendPlayerProgress(string playerIp, byte type, byte value, string id)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        foreach (string ip in connectedPlayers.Keys)
        {
            if (playerIp != ip && current.team == getCurrentPlayer(ip).team)
            {
                Send(ip, getProgressPacket(current.name, type, value, id), NetworkType.Progress);
            }
        }
    }

    private void receivePlayerProgress(string playerIp, byte[] data)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        if (data.Length < 3)
            return;

        bool initial = (data[0] & Protocol.InitialProgressBit) != 0;
        if (initial && _loopbackOnly && current != sessionHost)
            return;

        byte progressType = (byte)(data[0] & ~Protocol.InitialProgressBit);
        if (progressType >= TeamInfo.NUMBER_OF_PROGRESS_TYPES)
            return;
        byte progressValue = data[1];
        string progressId = Encoding.UTF8.GetString(data, 2, data.Length - 2);
        if (progressType == (byte)ProgressType.Flag && progressValue == 0)
            UpdateRooftopUnlock(current.team, progressId);

        // Add the progress to the server data, and if it's new send it to the rest of the players
        if (!Core.getTeamData(current.team).AddTeamProgress(progressId, progressType, progressValue))
        {
            Logger.ProgressBad($"Received duplicated or inferior progress from {current.name}: {progressId}, Type {progressType}, Value {progressValue}");
            return;
        }

        if (progressType >= 0 && progressType <= 5)
        {
            // Item
            Logger.ProgressGood($"{(progressValue == 0 ? "Received new" : "Lost an")} item from {current.name}: {progressId}");
        }
        else if (progressType == 6)
        {
            // Stat
            Logger.ProgressGood($"Received new stat upgrade from {current.name}: {progressId} level {progressValue + 1}");
        }
        else if (progressType == 7)
        {
            // Skill
            Logger.ProgressGood($"Received new skill from {current.name}: {progressId}");
        }
        else if (progressType == 8)
        {
            // Map cell
            Logger.ProgressGood($"Received new map cell from {current.name}: {progressId}");
        }
        else if (progressType == 9)
        {
            // Flag
            Logger.ProgressGood($"Received new flag from {current.name}: {progressId}");
        }
        else if (progressType == 10)
        {
            // Pers. object
            Logger.ProgressGood($"Received new pers. object from {current.name}: {progressId}");
        }
        else if (progressType == 11)
        {
            // Teleport
            Logger.ProgressGood($"Received new teleport location from {current.name}: {progressId}");
        }
        else if (progressType == 12)
        {
            // Church donation
            Logger.ProgressGood($"Received new tear donation from {current.name}: {progressValue}");
        }
        else if (progressType == 13)
        {
            // Miriam status
            Logger.ProgressGood($"Received new miriam status from {current.name}: {progressId}");
        }

        // If this is a stat upgrade, might have to do something extra with flask/flaskhealth
        if (progressType == 6)
        {
            if (progressId == "FLASK")
            {
                Logger.Info("Received flask level: " + progressValue);
                byte flaskHealthUpgrades = Core.getTeamData(current.team).GetTeamProgressValue(6, "FLASKHEALTH");
                progressValue -= flaskHealthUpgrades;
                Logger.Info("Flask level sent out: " + progressValue);
            }
            else if (progressId == "FLASKHEALTH")
            {
                byte flaskUpgrades = Core.getTeamData(current.team).GetTeamProgressValue(6, "FLASK");
                Logger.Info("Flask level stored: " + flaskUpgrades);
                Logger.Info("Flask level sent: " + (byte)(flaskUpgrades - progressValue));
                sendPlayerProgress(playerIp, 6, (byte)(flaskUpgrades - progressValue), "FLASK");
            }
        }

        byte outgoingType = initial && progressType == (byte)ProgressType.PersistentObject
            ? (byte)(progressType | Protocol.InitialProgressBit) : progressType;
        sendPlayerProgress(playerIp, outgoingType, progressValue, progressId);
    }

    private byte[] getProgressPacket(string nameOrStar, byte type, byte value, string id)
    {
        List<byte> bytes = addPlayerNameToData(nameOrStar);
        bytes.Add(type);
        bytes.Add(value);
        bytes.AddRange(Encoding.UTF8.GetBytes(id));
        return bytes.ToArray();
    }

    // Attack

    private void sendPlayerAttack(string playerIp, byte[] attackData)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        foreach (string ip in connectedPlayers.Keys)
        {
            if (playerIp != ip && current.isInSameScene(connectedPlayers[ip]))
            {
                // Send this player's attack
                Send(ip, getAttackPacket(current, attackData), NetworkType.Attack);
            }
        }
    }

    private void receivePlayerAttack(string playerIp, byte[] data)
    {
        sendPlayerAttack(playerIp, data);
    }

    // Boss damage is an event, not persistent team progress. Relay it only to
    // teammates currently in the same scene, without storing it on the server.
    private void receivePlayerBossDamage(string playerIp, byte[] data)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        if (current == null || current.sceneName == string.Empty || data.Length < 2 ||
            (_loopbackOnly && current != sessionHost))
            return;

        foreach (string ip in connectedPlayers.Keys)
        {
            if (playerIp != ip && current.team == connectedPlayers[ip].team && current.isInSameScene(connectedPlayers[ip]))
            {
                List<byte> packet = addPlayerNameToData(current.name);
                packet.AddRange(data);
                Send(ip, packet.ToArray(), NetworkType.BossDamage);
            }
        }
    }

    private void receivePlayerBossPlayerDamage(string playerIp, byte[] data)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        if (current == null || current.sceneName == string.Empty || data.Length < 2)
            return;

        int index = 0;
        if (TryReadEnemyDamageField(data, ref index, out string target) &&
            TryReadEnemyDamageField(data, ref index, out string scene) &&
            TryReadEnemyDamageField(data, ref index, out string id) &&
            id.StartsWith(Protocol.CommonEnemyDamagePrefix, StringComparison.Ordinal))
        {
            var team = Core.getTeamData(current.team);
            if (scene != current.sceneName || !Protocol.TryReadEnemyDamageId(id, out int version, out _) ||
                !team.EnemyRooms.TryGetValue(scene, out var room) || room.Version != version)
                return;
            foreach (var peer in connectedPlayers)
            {
                if (peer.Key == playerIp || peer.Value.name != target || peer.Value.team != current.team ||
                    peer.Value.sceneName != scene || (room.Executor != playerIp && room.Executor != peer.Key))
                    continue;
                var packet = addPlayerNameToData(current.name);
                packet.AddRange(data);
                Send(peer.Key, packet.ToArray(), NetworkType.BossPlayerDamage);
                break;
            }
            return;
        }

        bool bossHitRequest = data[0] == 1 && data[1] == (byte)'*';
        if (bossHitRequest && (!_loopbackOnly || sessionHost == null || current == sessionHost))
            return;

        foreach (string ip in connectedPlayers.Keys)
        {
            if (playerIp != ip && current.team == connectedPlayers[ip].team && current.isInSameScene(connectedPlayers[ip]) &&
                (!_loopbackOnly || current == sessionHost || connectedPlayers[ip] == sessionHost))
            {
                List<byte> packet = addPlayerNameToData(current.name);
                packet.AddRange(data);
                Send(ip, packet.ToArray(), NetworkType.BossPlayerDamage);
            }
        }
    }

    private static bool TryReadEnemyDamageField(byte[] data, ref int index, out string value)
    {
        value = null;
        if (index >= data.Length)
            return false;
        int count = data[index++];
        if (count > data.Length - index)
            return false;
        value = Encoding.UTF8.GetString(data, index, count);
        index += count;
        return true;
    }

    private void RefreshEnemyRoom(byte teamNumber, string scene, string joining = null, bool reset = false)
    {
        if (sessionHost == null || string.IsNullOrEmpty(scene))
            return;

        var team = Core.getTeamData(teamNumber);
        if (!team.EnemySyncEnabled)
        {
            if (joining != null)
                SendEnemyRoomMessage(joining, sessionHost.name, scene, 0, "authority/0");
            return;
        }

        team.EnemyRooms.TryGetValue(scene, out var room);
        // These encounters publish their choreography from the lobby host even if a guest entered first.
        bool needsHostExecutor = room?.UsesHostBossChoreography == true ||
            Protocol.IsTenPiedadRoom(scene) || Protocol.IsExpositoRoom(scene) ||
            Protocol.IsBurntFaceRoom(scene) || Protocol.IsThreeAnguishesRoom(scene) || WorldEvent.HasEvents(scene);
        string executor = null;
        foreach (var peer in connectedPlayers)
        {
            if (peer.Value.team != teamNumber || peer.Value.sceneName != scene || peer.Value.isWatchingOtherRoom)
                continue;
            if (needsHostExecutor && peer.Value == sessionHost)
            {
                executor = peer.Key;
                break;
            }
            if (peer.Key == room?.Executor)
            {
                executor = peer.Key;
                if (!needsHostExecutor)
                    break;
                continue;
            }
            if (executor == null || peer.Value == sessionHost)
                executor = peer.Key;
        }
        if (executor == null)
        {
            if (room == null)
                return;
            if (reset && !RoomEncounter.IsFinished(room.EncounterPhase) &&
                !room.WorldEvents.ContainsValue(WorldEvent.Finished))
                team.EnemyRooms.Remove(scene);
            else
            {
                if (reset)
                    ResetEnemyRoom(room);
                room.Executor = null;
                room.EncounterWait = null;
            }
            return;
        }

        if (room == null)
            team.EnemyRooms.Add(scene, room = new TeamInfo.EnemyRoom());
        bool changed = room.Executor != executor;
        if (reset && !room.ResetOnRespawn &&
            (room.EncounterPhase != RoomEncounter.Waiting || room.WorldEvents.ContainsValue(WorldEvent.Started) ||
             room.WorldEvents.ContainsValue(WorldEvent.Resumed)))
            return; // A teammate's checkpoint must not reset an occupied encounter.
        if (changed || reset)
        {
            room.Executor = executor;
            room.Shots.Clear();
            room.Version = ++_enemyRoomVersion;
            if (reset)
                ResetEnemyRoom(room);
            else
            {
                foreach (string key in new List<string>(room.Effects.Keys))
                    if (!key.StartsWith("trap/", StringComparison.Ordinal))
                        room.Effects.Remove(key);
                if (needsHostExecutor)
                    foreach (string key in new List<string>(room.Motion.Keys))
                        if (key.StartsWith(Protocol.ExpositoPoseMessage + "/", StringComparison.Ordinal) ||
                            key == Protocol.BurntFacePoseMessage || key == Protocol.ThreeAnguishesPoseMessage)
                            room.Motion.Remove(key);
            }
            Logger.Info($"[EnemyRoom] {scene} version={room.Version} executor={connectedPlayers[executor].name} reset={reset}");
            foreach (var peer in connectedPlayers)
                if (peer.Value.team == teamNumber && peer.Value.sceneName == scene)
                    SendEnemyRoomSnapshot(peer.Key, scene, room, reset);
        }
        else if (joining != null)
            SendEnemyRoomSnapshot(joining, scene, room, false);
    }

    private static void ResetEnemyRoom(TeamInfo.EnemyRoom room)
    {
        room.Life.Clear();
        room.Motion.Clear();
        room.Effects.Clear();
        room.Shots.Clear();
        room.EncounterWait = null;
        room.ConfessorWaveSide = 0;
        foreach (string id in new List<string>(room.WorldEvents.Keys))
            if (WorldEvent.IsRunning(room.WorldEvents[id]))
                room.WorldEvents.Remove(id);
        if (!RoomEncounter.IsFinished(room.EncounterPhase))
            room.EncounterPhase = RoomEncounter.Waiting;
        room.ResetOnRespawn = false;
    }

    private void SendEnemyRoomSnapshot(string playerIp, string scene, TeamInfo.EnemyRoom room, bool reset)
    {
        string name = connectedPlayers[room.Executor].name;
        SendEnemyRoomMessage(playerIp, name, scene, room.Version, reset ? "authority/1" : "authority/0");
        if (room.EncounterPhase != RoomEncounter.Waiting)
            SendEnemyRoomMessage(playerIp, name, scene, room.Version, RoomEncounter.StateMessage + "/" + room.EncounterPhase);
        else if (room.EncounterWait != null)
            SendEnemyRoomMessage(playerIp, name, scene, room.Version, room.EncounterWait);
        foreach (var worldEvent in room.WorldEvents)
            SendEnemyRoomMessage(playerIp, name, scene, room.Version,
                WorldEvent.StateMessage + "/" + worldEvent.Key + "/" + worldEvent.Value);
        if (room.ConfessorWaveSide != 0)
            SendEnemyRoomMessage(playerIp, name, scene, room.Version, WorldEvent.ConfessorSideMessage + "/" + room.ConfessorWaveSide);
        foreach (string state in room.Life.Values)
            SendEnemyRoomMessage(playerIp, name, scene, room.Version, state);
        foreach (string state in room.Motion.Values)
            SendEnemyRoomMessage(playerIp, name, scene, room.Version, state);
        foreach (string state in room.Effects.Values)
            SendEnemyRoomMessage(playerIp, name, scene, room.Version, state);
        if (room.Executor != playerIp)
            foreach (var shot in room.Shots.Values)
                Send(playerIp, shot.Encode(), NetworkType.Projectile);
        SendEnemyRoomMessage(playerIp, name, scene, room.Version, "ready");
    }

    private void SendEnemyRoomMessage(string playerIp, string sender, string scene, int version, string message)
    {
        SendEnemyAudioMessage(playerIp, sender, Protocol.CommonEnemyAudioPrefix + scene + "/" +
            version.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/" + message);
    }

    private void SendEnemyAudioMessage(string playerIp, string sender, string message)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(message);
        if (bytes.Length > byte.MaxValue)
            return;
        var packet = addPlayerNameToData(sender);
        packet.Add((byte)bytes.Length);
        packet.AddRange(bytes);
        Send(playerIp, packet.ToArray(), NetworkType.PlayerAudio);
    }

    private static bool AcceptEnemyAudio(PlayerInfo player, string message)
    {
        string prefix = Protocol.RoomEnemyAudioPrefix + player.sceneName + "/";
        if (player.isWatchingOtherRoom || !message.StartsWith(prefix, StringComparison.Ordinal))
            return false;

        string[] fields = message.Substring(prefix.Length).Split('/');
        if (fields[0] == "shot-sound")
            return fields.Length == 7;
        if (fields.Length < 2 || fields[1].Length == 0)
            return false;
        if (fields[0] == "audio-loop-end" && fields.Length == 2)
        {
            player.EnemyAudioLoops.Remove(fields[1]);
            return true;
        }
        if (!((fields[0] == "audio-loop" && (fields.Length == 7 || fields.Length == 9)) ||
              (fields[0] == Protocol.EnemyAudioRefresh && fields.Length == 9)))
            return false;

        var loops = player.EnemyAudioLoops;
        int now = Environment.TickCount;
        if (!loops.TryGetValue(fields[1], out var loop))
        {
            if (loops.Count >= 512)
            {
                foreach (string id in new List<string>(loops.Keys))
                    if (unchecked(now - loops[id].RefreshedAt) >= Protocol.EnemyAudioLoopTimeoutMs)
                        loops.Remove(id);
                if (loops.Count >= 512)
                    return true;
            }
            loops.Add(fields[1], loop = new PlayerInfo.EnemyAudioLoop());
        }
        loop.Message = message;
        loop.RefreshedAt = now;
        return true;
    }

    private void SendEnemyAudioSnapshot(string playerIp, PlayerInfo player)
    {
        int now = Environment.TickCount;
        foreach (var peer in connectedPlayers)
        {
            var emitter = peer.Value;
            if (peer.Key == playerIp || player.team != emitter.team || !player.isInSameScene(emitter))
                continue;
            foreach (var loop in emitter.EnemyAudioLoops.Values)
            {
                int age = unchecked(now - loop.RefreshedAt);
                if (age < 0 || age >= Protocol.EnemyAudioLoopTimeoutMs)
                    continue;
                string[] fields = loop.Message.Split('/');
                if (fields.Length == 12 && fields[4].StartsWith(Protocol.WorldAudioEventIdPrefix, StringComparison.Ordinal) &&
                    int.TryParse(fields[10], out int duration) && duration >= 0)
                    continue;
                fields[3] = "audio-loop";
                string message = string.Join("/", fields);
                if (fields.Length == 12)
                {
                    string withAge = message + "/" + age.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    if (Encoding.UTF8.GetByteCount(withAge) <= byte.MaxValue)
                        message = withAge;
                }
                SendEnemyAudioMessage(playerIp, emitter.name, message);
            }
        }
    }

    private void RelayProjectile(string ip, byte[] data)
    {
        var p = ProjectilePacket.Decode(data);
        if (p == null || p.Sender.Length != 0 || p.Kind == ShotKind.Seed ||
            !connectedPlayers.TryGetValue(ip, out var player) || player.sceneName != p.Room || player.isWatchingOtherRoom)
            return;
        var team = Core.getTeamData(player.team);
        if (!team.EnemySyncEnabled || !team.EnemyRooms.TryGetValue(p.Room, out var room) ||
            room.Version != p.Version || room.Executor == null || !connectedPlayers.ContainsKey(room.Executor) ||
            p.FromObserver == (room.Executor == ip)) return;
        p.Sender = player.name;
        if (p.FromObserver)
        {
            Send(room.Executor, p.Encode(), NetworkType.Projectile);
            return;
        }
        if (p.Pose || p.Terminal)
        {
            if (room.Shots.TryGetValue(p.Id, out var prior))
            {
                if (prior.Sequence >= p.Sequence) return;
            }
            else if (p.Kind != ShotKind.Begin || room.Shots.Count >= 1024) return;
        }
        byte[] wire = p.Encode();
        if (wire == null) return;
        if (p.Pose)
        {
            // A late observer resumes this pose. Do not replay the attacker's animation.
            p.Kind = ShotKind.Seed;
            room.Shots[p.Id] = p;
        }
        else if (p.Terminal) room.Shots.Remove(p.Id);
        foreach (var peer in connectedPlayers)
        {
            if (peer.Key == ip || peer.Value.team != player.team || peer.Value.sceneName != p.Room ||
                (p.Kind == ShotKind.Echo && peer.Value.name != p.Extra)) continue;
            Send(peer.Key, wire, NetworkType.Projectile);
        }
    }

    private void ReceiveEnemyRoomMessage(string playerIp, PlayerInfo player, string message)
    {
        string prefix = Protocol.CommonEnemyAudioPrefix + player.sceneName + "/";
        if (sessionHost == null || !message.StartsWith(prefix, StringComparison.Ordinal))
            return;
        var team = Core.getTeamData(player.team);
        string packet = message.Substring(prefix.Length);
        if (player == sessionHost && (packet == "config/on" || packet == "config/off"))
        {
            SetEnemyRoomSync(player.team, team, packet == "config/on");
            return;
        }

        int separator = packet.IndexOf('/');
        if (separator <= 0 || !int.TryParse(packet.Substring(0, separator), out int version) ||
            !team.EnemyRooms.TryGetValue(player.sceneName, out var room) || version != room.Version)
            return;

        string payload = packet.Substring(separator + 1);
        string[] fields = payload.Split('/');
        if (fields.Length < 2)
            return;
        if (fields[0] == "shot-sound" || fields[0] == "audio-loop" || fields[0] == "audio-loop-end")
        {
            bool validAudioPayload =
                (fields[0] == "shot-sound" && fields.Length == 7) ||
                (fields[0] == "audio-loop" && fields.Length == 7 && fields[1].Length > 0) ||
                (fields[0] == "audio-loop-end" && fields.Length == 2 && fields[1].Length > 0);
            if (!validAudioPayload)
                return;

            if (fields[0] == "audio-loop")
                RememberEnemyRoomMessage(room.Effects, "audio-loop/" + fields[1], payload);
            else if (fields[0] == "audio-loop-end")
                room.Effects.Remove("audio-loop/" + fields[1]);

            foreach (var peer in connectedPlayers)
                if (peer.Key != playerIp && peer.Value.team == player.team &&
                    peer.Value.sceneName == player.sceneName)
                    SendEnemyRoomMessage(peer.Key, player.name, player.sceneName, version, payload);
            return;
        }
        var encounter = RoomEncounter.Find(player.sceneName);
        if (fields[0] == RoomEncounter.RequestMessage)
        {
            if (!player.isWatchingOtherRoom && fields.Length == 2 && fields[1] == "1" &&
                encounter != RoomEncounterKind.None && room.EncounterPhase == RoomEncounter.Waiting &&
                room.Executor != playerIp)
                SendEnemyRoomMessage(room.Executor, player.name, player.sceneName, version, payload);
            return;
        }

        if (fields[0] == WorldEvent.ConfessorReadyMessage)
        {
            if (!player.isWatchingOtherRoom && fields.Length == 2 && fields[1] == "1" && room.Executor != playerIp &&
                WorldEvent.Find(player.sceneName, "confessor") != null &&
                room.WorldEvents.TryGetValue("confessor", out byte introPhase) && introPhase == WorldEvent.Started)
                SendEnemyRoomMessage(room.Executor, player.name, player.sceneName, version, payload);
            return;
        }

        if (fields[0] == WorldEvent.RequestMessage)
        {
            if (!player.isWatchingOtherRoom && fields.Length == 2 && room.Executor != playerIp &&
                WorldEvent.Find(player.sceneName, fields[1]) != null && !room.WorldEvents.ContainsKey(fields[1]))
                SendEnemyRoomMessage(room.Executor, player.name, player.sceneName, version, payload);
            return;
        }

        if (fields[0] == "execute")
        {
            if (room.Executor != playerIp && !player.isWatchingOtherRoom &&
                fields.Length == 3 && fields[1].Length > 0 && fields[2] == "0")
                SendEnemyRoomMessage(room.Executor, player.name, player.sceneName, version, payload);
            return;
        }

        if ((fields[0] == "hit" || fields[0] == "trap-use") && room.Executor != playerIp)
        {
            if (fields[0] == "trap-use" &&
                (fields.Length != 3 || (fields[2] != "0" && fields[2] != "1")))
                return;
            SendEnemyRoomMessage(room.Executor, player.name, player.sceneName, version, payload);
            return;
        }
        if (room.Executor != playerIp || fields[0] == "authority" || fields[0] == "ready" ||
            fields[0] == "hit" || fields[0] == "trap-use")
            return;

        switch (fields[0])
        {
            case WorldEvent.ConfessorSideMessage:
                if (player.sceneName != WorldEvent.ConfessorSideRoom || player.isWatchingOtherRoom || fields.Length != 2 ||
                    room.ConfessorWaveSide != 0 || !byte.TryParse(fields[1], out byte side) || side < 1 || side > 2 ||
                    !room.WorldEvents.TryGetValue("confessor", out byte arenaPhase) || arenaPhase != WorldEvent.Resumed)
                    return;
                room.ConfessorWaveSide = side;
                SendEnemyRoomMessage(playerIp, player.name, player.sceneName, version, payload);
                break;
            case WorldEvent.StateMessage:
                if (player.isWatchingOtherRoom || fields.Length != 3 ||
                    WorldEvent.Find(player.sceneName, fields[1]) is not WorldEvent worldEvent ||
                    !byte.TryParse(fields[2], out byte eventPhase))
                    return;
                room.WorldEvents.TryGetValue(worldEvent.Id, out byte previousPhase);
                if (!worldEvent.CanAdvance(previousPhase, eventPhase) ||
                    (previousPhase == WorldEvent.Waiting && !EncounterPartyInRoom(player.team, player.sceneName)))
                    return;
                room.WorldEvents[worldEvent.Id] = eventPhase;
                SendEnemyRoomMessage(playerIp, player.name, player.sceneName, version, payload);
                break;
            case RoomEncounter.StateMessage:
                if (player.isWatchingOtherRoom || fields.Length != 2 || !byte.TryParse(fields[1], out byte phase) ||
                    !RoomEncounter.CanAdvance(encounter, room.EncounterPhase, phase))
                    return;
                if (phase == RoomEncounter.Started &&
                    (room.EncounterWait == null || !EncounterPartyInRoom(player.team, player.sceneName)))
                    return;
                room.EncounterPhase = phase;
                room.EncounterWait = null;
                // The executor waits for this acknowledgement before closing the arena.
                if (phase == RoomEncounter.Started)
                    SendEnemyRoomMessage(playerIp, player.name, player.sceneName, version, payload);
                break;
            case RoomEncounter.WaitMessage:
                if (player.isWatchingOtherRoom || encounter == RoomEncounterKind.None || fields.Length != 3 ||
                    room.EncounterPhase != RoomEncounter.Waiting || room.EncounterWait != null ||
                    !IsEncounterCoordinate(fields[1]) || !IsEncounterCoordinate(fields[2]))
                    return;
                room.EncounterWait = payload;
                break;
            case RoomEncounter.LightningMessage:
                if (player.isWatchingOtherRoom || fields.Length != 3 || encounter != RoomEncounterKind.Perpetva ||
                    room.EncounterPhase == RoomEncounter.Waiting || RoomEncounter.IsFinished(room.EncounterPhase))
                    return;
                break;
            case "life":
                if (fields.Length != 3)
                    return;
                RememberEnemyRoomMessage(room.Life, fields[1], payload);
                if (fields[2] == "0")
                {
                    room.Motion.Remove(fields[1]);
                    if (fields[1].StartsWith(Protocol.ThreeAnguishesMinionPrefix, StringComparison.Ordinal))
                        room.Effects.Remove(Protocol.ThreeAnguishesSummonMessage + "/" + fields[1]);
                }
                break;
            case "motion":
                RememberEnemyRoomMessage(room.Motion, fields[1], payload);
                break;
            case Protocol.ExpositoPoseMessage:
                if (player != sessionHost || !Protocol.IsExpositoRoom(player.sceneName) ||
                    fields.Length != 3 || !byte.TryParse(fields[1], out byte firstPart) ||
                    firstPart >= Protocol.ExpositoPoseMaxParts || firstPart % Protocol.ExpositoPosePartsPerMessage != 0)
                    return;
                RememberEnemyRoomMessage(room.Motion, Protocol.ExpositoPoseMessage + "/" + firstPart, payload);
                break;
            case Protocol.BurntFacePoseMessage:
                if (player != sessionHost || !Protocol.IsBurntFaceRoom(player.sceneName) ||
                    fields.Length != 3 || fields[1] != "hands")
                    return;
                RememberEnemyRoomMessage(room.Motion, Protocol.BurntFacePoseMessage, payload);
                break;
            case Protocol.BurntFaceActionMessage:
                if (player != sessionHost || !Protocol.IsBurntFaceRoom(player.sceneName) || fields.Length != 4)
                    return;
                break;
            case Protocol.ThreeAnguishesPoseMessage:
                if (player != sessionHost || !Protocol.IsThreeAnguishesRoom(player.sceneName) ||
                    fields.Length != 3 || fields[1] != "body")
                    return;
                RememberEnemyRoomMessage(room.Motion, Protocol.ThreeAnguishesPoseMessage, payload);
                break;
            case Protocol.ThreeAnguishesSummonMessage:
                if (player != sessionHost || !Protocol.IsThreeAnguishesRoom(player.sceneName) || fields.Length != 7 ||
                    !fields[1].StartsWith(Protocol.ThreeAnguishesMinionPrefix, StringComparison.Ordinal))
                    return;
                RememberEnemyRoomMessage(room.Effects, Protocol.ThreeAnguishesSummonMessage + "/" + fields[1], payload);
                break;
            case Protocol.ThreeAnguishesTrapMessage:
                if (player != sessionHost || !Protocol.IsThreeAnguishesRoom(player.sceneName) ||
                    fields.Length != 2 || fields[1] != "fire")
                    return;
                break;
            case Protocol.ThreeAnguishesAttackMessage:
                if (player != sessionHost || !Protocol.IsThreeAnguishesRoom(player.sceneName) ||
                    !Protocol.IsThreeAnguishesAttackVisual(fields, 0))
                    return;
                break;
            case "trap-state":
                if (fields.Length != 8 || (fields[7] != "0" && fields[7] != "1"))
                    return;
                if (fields[7] == "1")
                    RememberEnemyRoomMessage(room.Effects, "trap/" + fields[1], payload);
                else
                    room.Effects.Remove("trap/" + fields[1]);
                break;
            case "trap-end":
                if (fields.Length != 2)
                    return;
                room.Effects.Remove("trap/" + fields[1]);
                break;
            case "native-particle":
                int particle = fields[1] == "fast" ? 2 : 1;
                if (fields.Length == particle + 3 && fields[particle] == "end")
                    room.Effects.Remove("particle/" + fields[particle + 1]);
                else if (fields.Length == particle + 16)
                    RememberEnemyRoomMessage(room.Effects, "particle/" + fields[particle], payload);
                else return;
                break;
        }

        foreach (var peer in connectedPlayers)
            if (peer.Key != playerIp && peer.Value.team == player.team &&
                (peer.Value.sceneName == player.sceneName || fields[0] == "reward"))
                SendEnemyRoomMessage(peer.Key, player.name, player.sceneName, version, payload);
    }

    private bool EncounterPartyInRoom(byte team, string scene)
    {
        foreach (var peer in connectedPlayers.Values)
            if (peer.team == team && (peer.sceneName != scene || peer.isWatchingOtherRoom))
                return false;
        return true;
    }

    private static bool IsEncounterCoordinate(string value) =>
        float.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture,
            out float coordinate) && !float.IsInfinity(coordinate) && !float.IsNaN(coordinate);

    private static void RememberEnemyRoomMessage(Dictionary<string, string> cache, string key, string payload)
    {
        if (cache.Count < 512 || cache.ContainsKey(key))
            cache[key] = payload;
    }

    private void SetEnemyRoomSync(byte teamNumber, TeamInfo team, bool enabled)
    {
        if (team.EnemySyncEnabled == enabled)
            return;
        team.EnemySyncEnabled = enabled;
        team.EnemyRooms.Clear();
        foreach (var peer in connectedPlayers)
            if (peer.Value.team == teamNumber && !string.IsNullOrEmpty(peer.Value.sceneName))
                RefreshEnemyRoom(teamNumber, peer.Value.sceneName, peer.Key);
    }

    private void ReceiveBossChoreography(string playerIp, byte[] data)
    {
        var source = getCurrentPlayer(playerIp);
        if (source == null || source != sessionHost || source.isWatchingOtherRoom || data.Length < 15)
            return;

        int sceneLength = data[0];
        int bossLengthOffset = 1 + sceneLength;
        if (sceneLength == 0 || bossLengthOffset >= data.Length ||
            Encoding.UTF8.GetString(data, 1, sceneLength) != source.sceneName)
            return;

        int bossLength = data[bossLengthOffset];
        int actorOffset = bossLengthOffset + 1 + bossLength;
        if (bossLength == 0 || actorOffset + 11 > data.Length || data[actorOffset + 5] > 1)
            return;

        byte actor = data[actorOffset];
        int targetEnd = actorOffset + 11 + data[actorOffset + 10];
        if (!BossAttackAim.TryReadOptional(data, targetEnd, out var aim) || (aim.HasValue && actor > 1))
            return;
        if (actor > Protocol.BossOldmanSummonActor && actor != Protocol.BossRoomAuthorityActor)
            return;
        var team = Core.getTeamData(source.team);
        if (team.EnemySyncEnabled)
        {
            if (!team.EnemyRooms.TryGetValue(source.sceneName, out var room))
                team.EnemyRooms.Add(source.sceneName, room = new TeamInfo.EnemyRoom());
            if (!room.UsesHostBossChoreography || room.Executor != playerIp)
            {
                room.UsesHostBossChoreography = true;
                RefreshEnemyRoom(source.team, source.sceneName);
            }
        }

        if (actor != Protocol.BossRoomAuthorityActor)
            receivePlayerBossMessage(playerIp, data, NetworkType.BossChoreography);
    }

    private void receivePlayerBossMessage(string playerIp, byte[] data, NetworkType type)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        if (current == null || data.Length < 2)
            return;

        string playerAudioMessage = null;
        bool shaftLeverAnimation = false;
        if (type == NetworkType.PlayerAudio && data[0] == data.Length - 1)
        {
            playerAudioMessage = Encoding.UTF8.GetString(data, 1, data[0]);
            shaftLeverAnimation = IsShaftLeverAnimationMessage(playerAudioMessage);
        }
        if (current.sceneName == string.Empty && !shaftLeverAnimation)
            return;

        if (_loopbackOnly && current != sessionHost &&
            (type == NetworkType.BossState || type == NetworkType.BossIntroStart ||
             type == NetworkType.BossBlockStart || type == NetworkType.ElderAction))
            return;

        if (playerAudioMessage != null)
        {
            string message = playerAudioMessage;
            if (message.StartsWith(Protocol.ExpositoGrabPrefix, StringComparison.Ordinal))
            {
                bool release = message.StartsWith(Protocol.ExpositoGrabPrefix + "release/", StringComparison.Ordinal);
                if ((!release && current != sessionHost) || !Protocol.IsExpositoRoom(current.sceneName) ||
                    current.isWatchingOtherRoom)
                    return;
            }
            if (message.StartsWith(Protocol.MelquiadesEffectPrefix, StringComparison.Ordinal) &&
                (current != sessionHost || current.isWatchingOtherRoom ||
                 (current.sceneName != Protocol.MelquiadesRoom && current.sceneName != Protocol.MelquiadesBossRushRoom) ||
                 !message.StartsWith(Protocol.MelquiadesEffectPrefix + current.sceneName + "/", StringComparison.Ordinal)))
                return;
            if (message.StartsWith(Protocol.SierpesEffectPrefix, StringComparison.Ordinal) &&
                (current != sessionHost || current.isWatchingOtherRoom ||
                 !message.StartsWith(Protocol.SierpesEffectPrefix + current.sceneName + "/", StringComparison.Ordinal)))
                return;
            if (message.StartsWith(Protocol.NativeBossAttackEffectPrefix, StringComparison.Ordinal) &&
                (current != sessionHost || current.isWatchingOtherRoom ||
                 !message.StartsWith(Protocol.NativeBossAttackEffectPrefix + current.sceneName + "/", StringComparison.Ordinal)))
                return;
            if (message.StartsWith(Protocol.PontiffEffectPrefix, StringComparison.Ordinal) &&
                (current != sessionHost || current.isWatchingOtherRoom || !Protocol.IsPontiffRoom(current.sceneName) ||
                 !message.StartsWith(Protocol.PontiffEffectPrefix + current.sceneName + "/", StringComparison.Ordinal)))
                return;
            string movementPrefix = ElevatorState.MotionPrefix + current.sceneName + "/";
            if (message.StartsWith(ElevatorState.MotionPrefix, StringComparison.Ordinal) &&
                !shaftLeverAnimation && !message.StartsWith(movementPrefix, StringComparison.Ordinal))
                return;
            string cabinPrefix = movementPrefix + "cabin/";
            string cabinMotionPrefix = movementPrefix + "cabin-motion/";
            if (message.StartsWith(cabinMotionPrefix, StringComparison.Ordinal))
                cabinPrefix = cabinMotionPrefix;
            if (message.StartsWith(cabinPrefix, StringComparison.Ordinal))
            {
                int end = message.IndexOf('/', cabinPrefix.Length);
                if (end < 0)
                    return;
                byte cabin = ElevatorState.Find(current.sceneName, message.Substring(cabinPrefix.Length, end - cabinPrefix.Length));
                if (!ElevatorState.IsCabin(cabin) ||
                    !Core.getTeamData(current.team).ElevatorTravels.TryGetValue(cabin, out string pilot) || pilot != playerIp)
                    return;
            }
            if (message.StartsWith(movementPrefix + "cabin-call", StringComparison.Ordinal))
            {
                string[] fields = message.Substring(movementPrefix.Length).Split('/');
                if (fields.Length == 2 && ElevatorState.TryReadTripId(fields[1], out Guid id))
                    ReceiveElevatorCall(playerIp, current, fields[0], id);
                return;
            }
            if (message.StartsWith(Protocol.CommonEnemyAudioPrefix, StringComparison.Ordinal))
            {
                ReceiveEnemyRoomMessage(playerIp, current, message);
                return;
            }
            if (message.StartsWith(Protocol.RoomEnemyAudioPrefix, StringComparison.Ordinal))
            {
                if (message == Protocol.RoomEnemyAudioPrefix + current.sceneName + "/audio-ready")
                {
                    SendEnemyAudioSnapshot(playerIp, current);
                    return;
                }
                if (!AcceptEnemyAudio(current, message))
                    return;
            }
        }

        int relayed = 0;
        foreach (string ip in connectedPlayers.Keys)
        {
            if (playerIp != ip && current.team == connectedPlayers[ip].team &&
                (current.isInSameScene(connectedPlayers[ip]) || shaftLeverAnimation))
            {
                List<byte> packet = addPlayerNameToData(current.name);
                packet.AddRange(data);
                Send(ip, packet.ToArray(), type);
                relayed++;
            }
        }
        if (shaftLeverAnimation)
            Logger.Info($"Relayed room-scoped elevator lever animation from {current.name}: {playerAudioMessage} peers={relayed}");
    }

    private static bool IsShaftLeverAnimationMessage(string message)
    {
        if (string.IsNullOrEmpty(message) || !message.StartsWith(ElevatorState.MotionPrefix, StringComparison.Ordinal))
            return false;

        string[] fields = message.Substring(ElevatorState.MotionPrefix.Length).Split('/');
        return fields.Length == 4 && fields[1] == "lever-animation" && fields[3] == "246" &&
            ElevatorState.IsShaftLever(ElevatorState.Find(fields[0], fields[2]));
    }

    // Proximity triggers are suppressed locally until the authoritative event
    // returns, so relay these events to the requesting player as well.
    private void receivePlayerProximityActivation(string playerIp, byte[] data)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        if (current == null || current.sceneName == string.Empty || data.Length < 2)
            return;

        foreach (string ip in connectedPlayers.Keys)
        {
            if (current.team == connectedPlayers[ip].team && current.isInSameScene(connectedPlayers[ip]))
            {
                List<byte> packet = addPlayerNameToData(current.name);
                packet.AddRange(data);
                Send(ip, packet.ToArray(), NetworkType.ProximityActivation);
            }
        }
    }

    // A guest may request a fight before the host has entered the matching room.
    // Route the request to teammates even across scenes so the host can reject it
    // explicitly instead of leaving the guest with a silently broken local fight.
    private void receivePlayerBossRequest(string playerIp, byte[] data)
    {
        if (!connectedPlayers.TryGetValue(playerIp, out PlayerInfo current))
            return;

        int sceneLength = Protocol.WardenScene.Length;
        int bossLength = Protocol.WardenBossId.Length;
        if (data.Length == sceneLength + bossLength + 2 &&
            data[0] == sceneLength && data[sceneLength + 1] == bossLength &&
            Encoding.UTF8.GetString(data, 1, sceneLength) == Protocol.WardenScene &&
            Encoding.UTF8.GetString(data, sceneLength + 2, bossLength) == Protocol.WardenBossId &&
            Core.getTeamData(current.team).GetTeamProgressSet((byte)ProgressType.Flag)
                .TryGetValue(Protocol.WardenDefeatedFlag, out byte flag) && flag == 0)
        {
            Send(playerIp, getProgressPacket("*", (byte)ProgressType.Flag, flag, Protocol.WardenDefeatedFlag),
                NetworkType.Progress);
            return;
        }

        if (data.Length < 2) return;
        foreach (var peer in connectedPlayers)
        {
            if (peer.Key == playerIp || peer.Value.team != current.team) continue;
            var packet = addPlayerNameToData(current.name);
            packet.AddRange(data);
            Send(peer.Key, packet.ToArray(), NetworkType.BossFightRequest);
        }
    }

    private void RelayBossReadiness(string playerIp, byte[] data)
    {
        var packet = BossReadyPacket.Decode(data);
        var sender = getCurrentPlayer(playerIp);
        if (packet == null || sender == null || sender.sceneName != packet.Room || sender.isWatchingOtherRoom)
            return;
        var coordinator = sessionHost;
        if (packet.Boss == RoomEncounter.ReadinessId)
        {
            if (packet.Stage != BossReadyStage.Entrance || RoomEncounter.Find(packet.Room) == RoomEncounterKind.None ||
                !Core.getTeamData(sender.team).EnemyRooms.TryGetValue(packet.Room, out var room) ||
                room.Executor == null || !connectedPlayers.TryGetValue(room.Executor, out coordinator)) return;
        }
        bool reply = packet.Kind == BossReadyKind.Ready;
        if (reply ? sender.name != packet.Guest || sender == coordinator : coordinator != null && sender != coordinator)
            return;
        foreach (var peer in connectedPlayers)
        {
            var recipient = peer.Value;
            if (peer.Key == playerIp || recipient.team != sender.team || recipient.sceneName != packet.Room ||
                recipient.isWatchingOtherRoom || (reply ? coordinator != null && recipient != coordinator : recipient.name != packet.Guest))
                continue;
            Send(peer.Key, data, NetworkType.BossReadiness);
        }
    }

    private void receivePlayerBossMessageAllTeam(string playerIp, byte[] data, NetworkType type)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        if (current == null || data.Length < 2 || (_loopbackOnly && current != sessionHost))
            return;

        foreach (string ip in connectedPlayers.Keys)
        {
            if (playerIp != ip && current.team == connectedPlayers[ip].team)
            {
                List<byte> packet = addPlayerNameToData(current.name);
                packet.AddRange(data);
                Send(ip, packet.ToArray(), type);
            }
        }
    }

    private void receivePlayerWorldReset(string playerIp, byte[] data)
    {
        if (data.Length != 1 || data[0] > 1 || !connectedPlayers.TryGetValue(playerIp, out PlayerInfo source))
            return;

        TeamInfo team = Core.getTeamData(source.team);
        if (data[0] == 0)
        {
            foreach (string room in new List<string>(team.EnemyRooms.Keys))
                RefreshEnemyRoom(source.team, room, reset: true);

            team.BreakableEpoch++;
            team.BrokenByScene.Clear();
            team.BreakableReservations.Clear();
            Logger.Info($"Reset shared breakables for team {source.team} at revision {team.BreakableEpoch}");
            foreach (var peer in connectedPlayers)
            {
                if (peer.Value.team == source.team)
                    sendBreakable(peer.Key, BreakableMessage.Reset, team.BreakableEpoch, string.Empty);
            }
        }
        else
        {
            if (source != sessionHost)
                return;
            foreach (var room in team.EnemyRooms.Values)
                room.ResetOnRespawn = true;
        }

        receivePlayerCoopState(playerIp, data, NetworkType.WorldReset);
    }

    private void sendBreakableSnapshot(string playerIp, PlayerInfo player)
    {
        if (string.IsNullOrEmpty(player.sceneName) || Encoding.UTF8.GetByteCount(player.sceneName) > byte.MaxValue)
            return;

        TeamInfo team = Core.getTeamData(player.team);
        if (team.BrokenByScene.TryGetValue(player.sceneName, out var broken))
        {
            foreach (string key in broken)
                sendBreakable(playerIp, BreakableMessage.Broken, team.BreakableEpoch, player.sceneName, key);
        }
        sendBreakable(playerIp, BreakableMessage.RoomReady, team.BreakableEpoch, player.sceneName);
    }

    private void receivePlayerBreakable(string playerIp, byte[] data)
    {
        if (data.Length < 6 || data.Length > 1034 ||
            !connectedPlayers.TryGetValue(playerIp, out PlayerInfo player) ||
            string.IsNullOrEmpty(player.sceneName) || Encoding.UTF8.GetByteCount(player.sceneName) > byte.MaxValue)
            return;

        TeamInfo team = Core.getTeamData(player.team);
        if (BitConverter.ToInt32(data, 1) != team.BreakableEpoch)
            return;

        var action = (BreakableMessage)data[0];
        bool commit = action == BreakableMessage.Commit || action == BreakableMessage.CommitWithOrientation;
        bool oriented = action == BreakableMessage.CommitWithOrientation;
        int keyOffset = oriented ? 10 : commit ? 9 : 5;
        if (data.Length <= keyOffset || data.Length - keyOffset > 1024 || (oriented && data[9] > 1))
            return;
        bool? flipX = oriented ? data[9] != 0 : (bool?)null;

        string key = Encoding.UTF8.GetString(data, keyOffset, data.Length - keyOffset);
        string reservationKey = player.sceneName + "\n" + key;
        if (action == BreakableMessage.Request)
        {
            if (team.BrokenByScene.TryGetValue(player.sceneName, out var broken) && broken.Contains(key))
                sendBreakable(playerIp, BreakableMessage.Broken, team.BreakableEpoch, player.sceneName, key);
            else if (team.BreakableReservations.TryGetValue(reservationKey, out string holder) && holder != playerIp)
                sendBreakable(playerIp, BreakableMessage.Busy, team.BreakableEpoch, player.sceneName, key);
            else
            {
                team.BreakableReservations[reservationKey] = playerIp;
                sendBreakable(playerIp, BreakableMessage.Granted, team.BreakableEpoch, player.sceneName, key);
            }
            return;
        }

        if ((!commit && action != BreakableMessage.Cancel) ||
            !team.BreakableReservations.TryGetValue(reservationKey, out string owner) || owner != playerIp)
            return;

        team.BreakableReservations.Remove(reservationKey);
        if (action == BreakableMessage.Cancel)
            return;

        if (!team.BrokenByScene.TryGetValue(player.sceneName, out var room))
        {
            room = new HashSet<string>();
            team.BrokenByScene.Add(player.sceneName, room);
        }
        if (!room.Add(key))
            return;

        float reward = BitConverter.ToSingle(data, 5);
        Logger.Info($"Confirmed breakable in {player.sceneName} for team {player.team}");
        foreach (var peer in connectedPlayers)
        {
            if (peer.Value.team != player.team)
                continue;
            if (player.isInSameScene(peer.Value))
                sendBreakable(peer.Key, BreakableMessage.Broken, team.BreakableEpoch, player.sceneName, key, flipX);
            if (peer.Key != playerIp && reward > 0f && !float.IsInfinity(reward))
            {
                List<byte> message = new() { (byte)BreakableMessage.Reward };
                message.AddRange(BitConverter.GetBytes(team.BreakableEpoch));
                message.AddRange(BitConverter.GetBytes(reward));
                Send(peer.Key, message.ToArray(), NetworkType.BreakableState);
            }
        }
    }

    private void sendBreakable(string playerIp, BreakableMessage action, int epoch, string scene, string key = "", bool? flipX = null)
    {
        byte[] sceneBytes = Encoding.UTF8.GetBytes(scene);
        bool oriented = action == BreakableMessage.Broken && flipX.HasValue;
        List<byte> message = new() { (byte)(oriented ? BreakableMessage.BrokenWithOrientation : action) };
        message.AddRange(BitConverter.GetBytes(epoch));
        message.Add((byte)sceneBytes.Length);
        message.AddRange(sceneBytes);
        if (oriented)
            message.Add(flipX.Value ? (byte)1 : (byte)0);
        message.AddRange(Encoding.UTF8.GetBytes(key));
        Send(playerIp, message.ToArray(), NetworkType.BreakableState);
    }

    private void receivePlayerCoopState(string playerIp, byte[] data, NetworkType type)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        if (current == null || data.Length != 1 || data[0] > 1)
            return;

        List<byte> packet = addPlayerNameToData(current.name);
        packet.AddRange(data);
        foreach (string ip in connectedPlayers.Keys)
        {
            if (playerIp != ip && current.team == connectedPlayers[ip].team)
                Send(ip, packet.ToArray(), type);
        }
        if (type == NetworkType.PartyLifeState && data[0] == 0)
        {
            var team = Core.getTeamData(current.team);
            foreach (string room in new List<string>(team.EnemyRooms.Keys))
                if (team.EnemyRooms[room].ResetOnRespawn)
                    RefreshEnemyRoom(current.team, room, reset: true);
        }
    }

    private byte[] getAttackPacket(PlayerInfo player, byte[] attackData)
    {
        List<byte> bytes = addPlayerNameToData(player.name);
        bytes.AddRange(attackData);
        return bytes.ToArray();
    }

    // Effect

    private void sendPlayerEffect(string playerIp, byte[] effect)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        foreach (string ip in connectedPlayers.Keys)
        {
            if (playerIp != ip && current.isInSameScene(connectedPlayers[ip]))
            {
                // Send this player's attack
                Send(ip, getEffectPacket(current, effect), NetworkType.Effect);
            }
        }
    }

    private void receivePlayerEffect(string playerIp, byte[] data)
    {
        if (data.Length == 1 || data.Length == 2 || data.Length == 5 || data.Length == 7)
            sendPlayerEffect(playerIp, data);
    }

    private byte[] getEffectPacket(PlayerInfo player, byte[] effect)
    {
        List<byte> bytes = addPlayerNameToData(player.name);
        bytes.AddRange(effect);
        return bytes.ToArray();
    }

    // Ping

    private void SendPing(string playerIp, float time)
    {
        var bytes = new List<byte>();
        bytes.AddRange(BitConverter.GetBytes(time));

        foreach (var player in getPlayers())
        {
            if (player.Key == playerIp)
                continue;

            string name = player.Value.name;
            ushort ping = player.Value.ping;

            byte[] nameBytes = Encoding.UTF8.GetBytes(name);
            bytes.Add((byte)nameBytes.Length);
            bytes.AddRange(nameBytes);
            bytes.AddRange(BitConverter.GetBytes(ping));
        }

        Send(playerIp, bytes.ToArray(), NetworkType.Ping);
    }

    private void ReceivePing(string playerIp, byte[] data)
    {
        if (data.Length != 6) return;
        float time = BitConverter.ToSingle(data, 0);
        if (float.IsNaN(time) || float.IsInfinity(time) || time < 0f) return;
        ushort ping = BitConverter.ToUInt16(data, 4);

        PlayerInfo current = getCurrentPlayer(playerIp);
        current.ping = ping;
        CheckRooftopPilot(current.team);

        SendPing(playerIp, time);
    }

}
