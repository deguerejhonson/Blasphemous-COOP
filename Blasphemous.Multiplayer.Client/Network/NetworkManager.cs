using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Client.Map;
using Blasphemous.Multiplayer.Client.Notifications;
using Blasphemous.Multiplayer.Client.Players;
using Blasphemous.Multiplayer.Client.ProgressSync;
using Blasphemous.Multiplayer.Client.ProgressSync.Helpers.PersistentObjects;
using Blasphemous.Multiplayer.Client.PvP.Models;
using Blasphemous.Multiplayer.Common;
using Blasphemous.Multiplayer.Common.Enums;
using Framework.Managers;
using Gameplay.GameControllers.Entities;
using SimpleTCP;
using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using Steamworks;

namespace Blasphemous.Multiplayer.Client.Network
{
    public class NetworkManager
    {
        private ConnectionStatus _connectionStatus = ConnectionStatus.Disconnected;
        private SimpleTcpClient _client;
        private string _serverIp = string.Empty;
        private bool _usingSteamP2P;

        public bool IsConnected => _connectionStatus == ConnectionStatus.Connected && (_client != null || _usingSteamP2P);
        internal bool HasConnection => _connectionStatus != ConnectionStatus.Disconnected;
        internal bool IsSteamGuest => _usingSteamP2P;
        internal bool IsArriving => _connectionStatus == ConnectionStatus.Arriving;
        public string ServerIP => _serverIp;

        private readonly List<byte> sendingQueue = new ();
        private readonly List<byte> receivingQueue = new ();
        private static readonly object datalock = new object();
        private readonly HashSet<NetworkType> _loggedReceiveErrors = new();

        // Connection

        public bool Connect(string server, int port, string room, string player, string password, byte team)
        {
            if (!Main.Multiplayer.CurrentlyInLevel || _connectionStatus != ConnectionStatus.Disconnected)
                return false;

            try
            {
                _client = new SimpleTcpClient();
                _client.Connect(server, port);
                _client.DataReceived += ReceiveMessage;
                _client.TcpClient.NoDelay = true;
            }
            catch (System.Net.Sockets.SocketException)
            {
                ModLog.Info("Failed to establish connection");
                OnConnect?.Invoke(false, RefusalType.Connection);
                return false;
            }

            OnConnectOld(server, room, player, password, team);
            return true;
        }

        public bool ConnectSteam(CSteamID host, string room, string player, string password, byte team)
        {
            if (!Main.Multiplayer.CurrentlyInLevel || _connectionStatus != ConnectionStatus.Disconnected || host == SteamUser.GetSteamID())
                return false;

            _usingSteamP2P = true;
            OnConnectOld("Steam", room, player, password, team);
            return true;
        }

        public void ReportConnectFailure()
        {
            _connectionStatus = ConnectionStatus.Disconnected;
            _usingSteamP2P = false;
            _worldBaseline = null;
            _worldBaselineReceived = 0;
            _nextWorldBaselineRequest = 0f;
            sendingQueue.Clear();
            OnConnect?.Invoke(false, RefusalType.Connection);
        }

        public void Disconnect()
        {
            try
            {
                if (_usingSteamP2P)
                    Main.Multiplayer.SteamSessionManager.CloseClientP2P();
                else if (_client != null)
                {
                    _client.DataReceived -= ReceiveMessage;
                    _client.Disconnect();
                }
            }
            finally
            {
                OnDisconnect();
            }
        }

        private void OnConnectOld(string ipAddress, string room, string player, string password, byte team)
        {
            Main.Multiplayer.PingManager.Reset();
            ModLog.Info("Established basic connection");

            _connectionStatus = ConnectionStatus.Attempting;
            _serverIp = ipAddress;
            SendIntro(room, player, password, team);

            Main.Multiplayer.SetPlayerData(player, team);
        }

        private void OnDisconnect()
        {
            bool wasConnected = IsConnected;
            _connectionStatus = ConnectionStatus.Disconnected;
            _serverIp = string.Empty;
            _client = null;
            _usingSteamP2P = false;
            _worldBaseline = null;
            _worldBaselineReceived = 0;
            _nextWorldBaselineRequest = 0f;
            sendingQueue.Clear();
            lock (datalock) receivingQueue.Clear();

            ModLog.Info("Disconnected from server");
            Main.Multiplayer.OnDisconnect(wasConnected);
        }

        // Server

        private void QueueMesssage(byte[] data, NetworkType type)
        {
            if (data == null || data.Length == 0 || data.Length > ushort.MaxValue || _connectionStatus == ConnectionStatus.Disconnected ||
                (_usingSteamP2P && !IsConnected && type != NetworkType.Intro &&
                    (type != NetworkType.WorldBaseline || !IsArriving)))
                return;

            List<byte> bytes = new();
            bytes.AddRange(BitConverter.GetBytes((ushort)data.Length));
            bytes.Add((byte)type);
            bytes.AddRange(data);

            sendingQueue.AddRange(bytes);
        }

        public void SendQueue()
        {
            if (sendingQueue.Count == 0 || _connectionStatus == ConnectionStatus.Disconnected) return;

            try
            {
                byte[] outgoing = sendingQueue.ToArray();
                if (_usingSteamP2P)
                    Main.Multiplayer.SteamSessionManager.SendToHost(outgoing);
                else
                    _client.Write(outgoing);
            }
            catch (System.IO.IOException)
            {
                OnDisconnect();
            }
            finally
            {
                sendingQueue.Clear();
            }
        }

        // Data should be formatted as length length type data
        private void ReceiveMessage(object sender, DataReceivedEventArgs message)
        {
            lock (datalock)
            {
                receivingQueue.AddRange(message.data);
            }
        }

        public void ReceiveP2PData(byte[] data)
        {
            if (data == null || data.Length == 0) return;
            lock (datalock)
            {
                receivingQueue.AddRange(data);
            }
        }

        public void ProcessQueue()
        {
            lock (datalock)
            {
                if (receivingQueue.Count == 0) return;

                int startIdx = 0;
                const int headerLength = 3;
                while (receivingQueue.Count - startIdx >= headerLength)
                {
                    int length = receivingQueue[startIdx] | (receivingQueue[startIdx + 1] << 8);
                    int frameLength = headerLength + length;
                    if (receivingQueue.Count - startIdx < frameLength)
                        break;

                    var type = (NetworkType)receivingQueue[startIdx + 2];
                    var messageData = new byte[length];
                    receivingQueue.CopyTo(startIdx + headerLength, messageData, 0, length);
                    startIdx += frameLength;
#if COOP_DEBUG_TOOLS
                    long dispatchStart = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
                    try
                    {
                        DispatchMessage(type, messageData);
                    }
                    catch (Exception exception)
                    {
                        if (_loggedReceiveErrors.Add(type))
                            ModLog.Error($"[CoopNetwork] Failed to process {type}: {exception}");
                    }
#if COOP_DEBUG_TOOLS
                    CoopFrameTiming.RecordDispatch(type, dispatchStart);
#endif
                    if (_connectionStatus == ConnectionStatus.Disconnected)
                        return;
                }

                if (startIdx > 0)
                    receivingQueue.RemoveRange(0, startIdx);
            }
        }

        private void DispatchMessage(NetworkType type, byte[] messageData)
        {
            switch (type)
                    {
                case NetworkType.PositionSeed:
                case NetworkType.Position: ReceivePosition(messageData); break;
                case NetworkType.Animation: ReceiveAnimation(messageData); break;
                case NetworkType.Direction: ReceiveDirection(messageData); break;
                case NetworkType.EnterScene: ReceiveEnterScene(messageData); break;
                case NetworkType.LeaveScene: ReceiveLeaveScene(messageData); break;
                case NetworkType.Skin: ReceiveSkin(messageData); break;
                case NetworkType.Team: ReceiveTeam(messageData); break;
                case NetworkType.Connection: ReceiveConnection(messageData); break;
                case NetworkType.Intro: ReceiveIntro(messageData); break;
                case NetworkType.Progress: ReceiveProgress(messageData); break;
                case NetworkType.Attack: ReceiveAttack(messageData); break;
                case NetworkType.Effect: ReceiveEffect(messageData); break;
                case NetworkType.Ping: ReceivePing(messageData); break;
                case NetworkType.BossDamage: ReceiveBossDamage(messageData); break;
                case NetworkType.BossFightStart: ReceiveBossFightStart(messageData); break;
                case NetworkType.BossIntroStart: ReceiveBossIntroStart(messageData); break;
                case NetworkType.PlayerAudio: ReceivePlayerAudio(messageData); break;
                case NetworkType.MapMark: ReceiveMapMark(messageData); break;
                case NetworkType.WorldBaseline: ReceiveWorldBaseline(messageData); break;
                case NetworkType.GuiltFragments:
                    int guiltOffset = ExtractNameFromData(messageData, out string guiltOwner);
                    if (GuiltFragmentState.HasValidHeader(messageData, guiltOffset))
                        GuiltSync.Receive(guiltOwner, messageData, guiltOffset);
                    break;
                case NetworkType.ElevatorState: WorldMovementSync.ReceiveElevatorState(messageData); break;
                case NetworkType.UniversalWorldState: MultiFloorElevatorSync.Receive(messageData); break;
                case NetworkType.ElevatorTransfer:
                    int offset = ExtractNameFromData(messageData, out string pilot);
                    if (offset >= 0 && messageData.Length - offset == 18)
                        WorldMovementSync.ReceiveTransfer(pilot, messageData, offset);
                    break;
                case NetworkType.ProximityActivation: ReceiveProximityActivation(messageData); break;
                case NetworkType.ElderAction: ReceiveElderAction(messageData); break;
                case NetworkType.BossChoreography: ReceiveBossChoreography(messageData); break;
                case NetworkType.BossState: ReceiveBossState(messageData); break;
                case NetworkType.BossFightRequest: ReceiveBossFightRequest(messageData); break;
                case NetworkType.BossFightDenied: ReceiveBossFightDenied(messageData); break;
                case NetworkType.Projectile: EnemySync.ReceiveProjectile(ProjectilePacket.Decode(messageData)); break;
                case NetworkType.BossReadiness: BossSync.BossReadiness.Receive(BossReadyPacket.Decode(messageData)); break;
                case NetworkType.BossBlockStart: ReceiveBossBlockStart(messageData); break;
                case NetworkType.BossPlayerDamage: ReceiveBossPlayerDamage(messageData); break;
                case NetworkType.WorldReset: ReceiveWorldReset(messageData); break;
                case NetworkType.BreakableState: ReceiveBreakable(messageData); break;
                case NetworkType.PlayerVitals: ReceivePlayerVitals(messageData); break;
                case NetworkType.PlayerNameColor: ReceiveNameColor(messageData); break;
                case NetworkType.PlayerMapCell: ReceiveMapCell(messageData); break;
                case NetworkType.PartyLifeState: ReceivePartyLifeState(messageData); break;
            }
        }

        private int ExtractNameFromData(byte[] data, out string name)
        {
            byte nameLength = data[0];
            name = Encoding.UTF8.GetString(data, 1, nameLength);
            return nameLength + 1;
        }

        internal void SendNameColor(byte color) =>
            QueueMesssage(new[] { color }, NetworkType.PlayerNameColor);

        private void ReceiveNameColor(byte[] data)
        {
            if (data.Length < 2 || data.Length != data[0] + 2)
                return;

            int start = ExtractNameFromData(data, out string playerName);
            byte color = data[start];
            if (color >= PlayerNameColors.Count && color != byte.MaxValue)
                return;

            if (playerName == Main.Multiplayer.PlayerName)
                PlayerNameColors.ApplyAssigned(color);
            else
                Main.Multiplayer.OtherPlayerManager.ReceiveNameColor(playerName, color);
        }

        internal void SendPlayerVitals(byte health, byte color)
        {
            QueueMesssage(new[] { health, color }, NetworkType.PlayerVitals);
        }

        private void ReceivePlayerVitals(byte[] data)
        {
            if (data.Length < 3 || data.Length != data[0] + 3)
                return;

            int start = ExtractNameFromData(data, out string playerName);
            if (data[start] <= 100 && data[start + 1] <= 6)
                Main.Multiplayer.OtherPlayerManager.ReceiveVitals(playerName, data[start]);
        }

        internal void SendMapCell(int x, int y)
        {
            List<byte> bytes = new();
            bytes.AddRange(BitConverter.GetBytes(x));
            bytes.AddRange(BitConverter.GetBytes(y));
            QueueMesssage(bytes.ToArray(), NetworkType.PlayerMapCell);
        }

        private void ReceiveMapCell(byte[] data)
        {
            if (data.Length < 9 || data.Length != data[0] + 9)
                return;

            int start = ExtractNameFromData(data, out string name);
            var player = Main.Multiplayer.OtherPlayerManager.FindConnectedPlayer(name);
            if (player == null)
                return;

            player.MapCell = new Vector2Int(BitConverter.ToInt32(data, start), BitConverter.ToInt32(data, start + 4));
            Main.Multiplayer.MapManager.QueueMapUpdate();
        }

        // Position

        public void SendPosition(Vector2 position, byte? animation = null, bool initial = false)
        {
            List<byte> bytes = new();
            bytes.AddRange(BitConverter.GetBytes(position.x));
            bytes.AddRange(BitConverter.GetBytes(position.y));
            if (animation.HasValue)
                bytes.Add(animation.Value);
            QueueMesssage(bytes.ToArray(), initial ? NetworkType.PositionSeed : NetworkType.Position);
        }

        private void ReceivePosition(byte[] data)
        {
            int startIdx = ExtractNameFromData(data, out string playerName);
            int length = data.Length - startIdx;
            if (length != 8 && length != 9)
                return;
            float xpos = BitConverter.ToSingle(data, startIdx);
            float ypos = BitConverter.ToSingle(data, startIdx + 4);

            byte? animation = length == 9 ? data[startIdx + 8] : (byte?)null;
            Main.Multiplayer.OtherPlayerManager.ReceivePosition(playerName, new Vector2(xpos, ypos), animation);
        }

        // Animation

        public void SendAnimation(byte animation)
        {
            QueueMesssage(new byte[] { animation }, NetworkType.Animation);
        }

        private void ReceiveAnimation(byte[] data)
        {
            int startIdx = ExtractNameFromData(data, out string playerName);
            byte animation = data[startIdx];

            Main.Multiplayer.OtherPlayerManager.ReceiveAnimation(playerName, animation);
        }

        // Direction

        public void SendDirection(bool direction)
        {
            QueueMesssage(BitConverter.GetBytes(direction), NetworkType.Direction);
        }

        private void ReceiveDirection(byte[] data)
        {
            int startIdx = ExtractNameFromData(data, out string playerName);
            bool directon = BitConverter.ToBoolean(data, startIdx);

            Main.Multiplayer.OtherPlayerManager.ReceiveDirection(playerName, directon);
        }

        // Enter scene

        public void SendEnterScene(string sceneName, bool observing = false)
        {
            Main.Multiplayer.BreakableSyncManager.EnterScene(sceneName);
            string scene = observing ? Protocol.SpectatorScenePrefix + sceneName : sceneName;
            QueueMesssage(Encoding.UTF8.GetBytes(scene), NetworkType.EnterScene);
        }

        internal void SendUniversalWorldState(byte[] state) => QueueMesssage(state, NetworkType.UniversalWorldState);

        internal void SendElevatorState(byte index, ElevatorUpdate update, byte state) =>
            QueueMesssage(new[] { index, (byte)update, state }, NetworkType.ElevatorState);

        internal void SendMapMark(string map, int x, int y, byte type) =>
            QueueMesssage(MapMark.Pack(map, MapMark.Cell(x, y), type), NetworkType.MapMark);

        internal void SendGuiltFragments(byte[] state) => QueueMesssage(state, NetworkType.GuiltFragments);

        private byte[] _worldBaseline;
        private int _worldBaselineReceived;
        private float _nextWorldBaselineRequest;

        internal void RequestWorldBaseline()
        {
            if (GuestWorldBaseline.HasPendingWorld || GuestWorldBaseline.Ready || _worldBaseline != null ||
                UnityEngine.Time.realtimeSinceStartup < _nextWorldBaselineRequest)
                return;
            _nextWorldBaselineRequest = UnityEngine.Time.realtimeSinceStartup + 1.5f;
            QueueMesssage(new byte[] { 0 }, NetworkType.WorldBaseline);
        }

        private void ReceiveWorldBaseline(byte[] data)
        {
            if (data.Length < 2)
                return;
            if (data[0] == 0 && Main.Multiplayer.SteamSessionManager.IsHost && data[1] == data.Length - 2)
            {
                byte[] snapshot = GuestWorldBaseline.CaptureNetwork();
                if (snapshot == null)
                    return;
                for (int offset = 0; offset < snapshot.Length; offset += Protocol.WorldBaselineChunkBytes)
                {
                    int count = Math.Min(Protocol.WorldBaselineChunkBytes, snapshot.Length - offset);
                    var reply = new byte[data.Length + Protocol.WorldBaselineChunkHeader + count];
                    data.CopyTo(reply, 0);
                    reply[0] = 1;
                    BitConverter.GetBytes(snapshot.Length).CopyTo(reply, data.Length);
                    BitConverter.GetBytes(offset).CopyTo(reply, data.Length + sizeof(int));
                    Array.Copy(snapshot, offset, reply, data.Length + Protocol.WorldBaselineChunkHeader, count);
                    QueueMesssage(reply, NetworkType.WorldBaseline);
                }
            }
            else if (data[0] == 1 && IsArriving && _usingSteamP2P && !GuestWorldBaseline.HasPendingWorld && !GuestWorldBaseline.Ready)
                ReceiveWorldBaselineChunk(data);
        }

        private void ReceiveWorldBaselineChunk(byte[] data)
        {
            const int routeHeader = 1;
            const int header = routeHeader + Protocol.WorldBaselineChunkHeader;
            if (!Protocol.TryReadWorldBaselineChunk(data, routeHeader, out int total, out int offset))
                return;
            int count = data.Length - header;

            if (offset == 0)
            {
                _worldBaseline = new byte[total];
                _worldBaselineReceived = 0;
            }
            if (_worldBaseline?.Length != total || offset != _worldBaselineReceived)
            {
                _worldBaseline = null;
                _worldBaselineReceived = 0;
                return;
            }

            Array.Copy(data, header, _worldBaseline, offset, count);
            _worldBaselineReceived += count;
            if (_worldBaselineReceived == total)
            {
                var complete = _worldBaseline;
                _worldBaseline = null;
                _worldBaselineReceived = 0;
                if (!GuestWorldBaseline.StageNetwork(complete))
                    ModLog.Warn("[CoopSave] Host world data was incomplete or invalid");
            }
        }

        internal void RestoreMapMark(string map, string owner, int x, int y, byte type)
        {
            byte[] name = Encoding.UTF8.GetBytes(owner);
            if (name.Length == 0 || name.Length > byte.MaxValue)
                return;
            var bytes = new List<byte> { (byte)name.Length };
            bytes.AddRange(name);
            bytes.AddRange(MapMark.Pack(map, MapMark.Cell(x, y), type));
            QueueMesssage(bytes.ToArray(), NetworkType.MapMarkRestore);
        }

        private void ReceiveMapMark(byte[] data)
        {
            int offset = ExtractNameFromData(data, out string owner);
            if (!MapMark.TryRead(data, offset, out string map, out long position, out byte type))
                return;
            var cell = new Framework.Map.CellKey((int)(position >> 32), (int)position);
            SessionMapMarks.Receive(map, owner, cell, type);
        }

        internal void SendElevatorTransfer(byte source, byte floor, Guid trip)
        {
            var data = new byte[18];
            data[0] = source;
            data[1] = floor;
            trip.ToByteArray().CopyTo(data, 2);
            QueueMesssage(data, NetworkType.ElevatorTransfer);
        }

        private void ReceiveEnterScene(byte[] data)
        {
            int startIdx = ExtractNameFromData(data, out string playerName);
            string scene = Encoding.UTF8.GetString(data, startIdx, data.Length - startIdx);

            bool observing = scene.StartsWith(Protocol.SpectatorScenePrefix, StringComparison.Ordinal);
            if (observing)
                scene = scene.Substring(Protocol.SpectatorScenePrefix.Length);
            Main.Multiplayer.OtherPlayerManager.ReceiveEnterScene(playerName, scene, observing);
        }

        // Leave scene

        public void SendLeaveScene()
        {
            Main.Multiplayer.BreakableSyncManager.LeaveScene();
            QueueMesssage(new byte[] { 0 }, NetworkType.LeaveScene);
        }

        private void ReceiveLeaveScene(byte[] data)
        {
            string playerName = Encoding.UTF8.GetString(data);

            Main.Multiplayer.OtherPlayerManager.ReceiveLeaveScene(playerName);
        }

        // Skin

        public void SendSkin(string skinName)
        {
            if (string.IsNullOrEmpty(skinName))
            {
                ModLog.Error("Skin name is invalid");
                skinName = "PENITENT_DEFAULT";
            }

            bool originalSkin = PlayerStatus.IsOriginalSkin(skinName);
            List<byte> bytes = new ();

            if (originalSkin)
            {
                bytes.Add(0);
                bytes.AddRange(Encoding.UTF8.GetBytes(skinName));
            }
            else
            {
                bytes.Add(1);
                bytes.AddRange(Core.ColorPaletteManager.GetColorPaletteById(skinName).texture.EncodeToPNG());
            }

            QueueMesssage(bytes.ToArray(), NetworkType.Skin);
        }

        private void ReceiveSkin(byte[] data)
        {
            int startIdx = ExtractNameFromData(data, out string playerName);

            PlayerStatus player = Main.Multiplayer.OtherPlayerManager.FindConnectedPlayer(playerName);
            if (player == null) return;

            bool originalSkin = data[startIdx] == 0;
            if (originalSkin)
            {
                string skinName = Encoding.UTF8.GetString(data, startIdx + 1, data.Length - startIdx - 1);
                player.SetSkinTexture(skinName);
            }
            else
            {
                byte[] skinData = new byte[data.Length - startIdx - 1];
                for (int i = 0; i < skinData.Length; i++)
                {
                    skinData[i] = data[startIdx + 1 + i];
                }
                player.SetSkinTexture(skinData);
            }
        }

        // Team

        public void SendTeam(byte team)
        {
            QueueMesssage(new byte[] { team }, NetworkType.Team);
        }

        private void ReceiveTeam(byte[] data)
        {
            int startIdx = ExtractNameFromData(data, out string playerName);
            byte team = data[startIdx];

            Main.Multiplayer.OtherPlayerManager.ReceiveTeam(playerName, team);
        }

        // Connection

        public void SendConnection()
        {
            // A client will never send a player connection, this is only sent by the server
        }

        private void ReceiveConnection(byte[] data)
        {
            int startIdx = ExtractNameFromData(data, out string playerName);
            bool connected = BitConverter.ToBoolean(data, startIdx);

            if (connected)
            {
                // Add this player to the list of connected players
                Main.Multiplayer.OtherPlayerManager.AddConnectedPlayer(playerName);
            }
            else
            {
                // Remove this player from the list of connected players
                Main.Multiplayer.OtherPlayerManager.ReceiveLeaveScene(playerName);
                Main.Multiplayer.OtherPlayerManager.RemoveConnectedPlayer(playerName);
                Main.Multiplayer.WorldResetManager.ForgetTeammate(playerName);
            }
            Main.Multiplayer.NotificationManager.DisplayNotification(
                $"{playerName} {NotificationText.English(connected ? "join" : "leave")}");
        }

        // Intro

        public void SendIntro(string room, string player, string password, byte team)
        {
            var bytes = new List<byte>();
            bytes.Add(Protocol.NetworkVersion);

            foreach (string value in new[] { room, player, password })
            {
                byte[] encoded = Encoding.UTF8.GetBytes(value);
                bytes.Add((byte)encoded.Length);
                bytes.AddRange(encoded);
            }

            bytes.Add(team);

            QueueMesssage(bytes.ToArray(), NetworkType.Intro);
        }

        private void ReceiveIntro(byte[] data)
        {
            RefusalType response = (RefusalType)data[0];
            bool success = response == RefusalType.Accepted;

            ModLog.Info($"Established full connection (Success: {success})");

            if (success)
            {
                if (_usingSteamP2P)
                {
                    _connectionStatus = ConnectionStatus.Arriving;
                    Main.Multiplayer.SteamSessionManager.BeginGuestArrival();
                    return;
                }
                _connectionStatus = ConnectionStatus.Connected;
            }
            else
            {
                // Rejected from server
                Disconnect();
            }

            OnConnect?.Invoke(success, response);
        }

        internal void CompleteGuestArrival()
        {
            if (!IsArriving)
                return;
            _connectionStatus = ConnectionStatus.Connected;
            OnConnect?.Invoke(true, RefusalType.Accepted);
        }

        // Progress

        public void SendProgress(ProgressUpdate progress)
        {
            if (!progress.ShouldSyncProgress(Main.Multiplayer.config))
                return;

            List<byte> bytes = new ();
            byte type = (byte)progress.Type;
            if (Main.Multiplayer.ProgressManager.SendingInitialProgress)
                type |= Protocol.InitialProgressBit;
            bytes.Add(type);
            bytes.Add(progress.Value);
            bytes.AddRange(Encoding.UTF8.GetBytes(progress.Id));

            QueueMesssage(bytes.ToArray(), NetworkType.Progress);
        }

        private void ReceiveProgress(byte[] data)
        {
            int startIdx = ExtractNameFromData(data, out string playerName);
            byte wireType = data[startIdx];
            ProgressType progressType = (ProgressType)(wireType & ~Protocol.InitialProgressBit);
            byte progressValue = data[startIdx + 1];
            string progressId = Encoding.UTF8.GetString(data, startIdx + 2, data.Length - startIdx - 2);
            bool isSnapshot = playerName == "*" || (wireType & Protocol.InitialProgressBit) != 0;

            ProgressUpdate progress = new ProgressUpdate(progressId, progressType, progressValue, isSnapshot);
            if (!Main.Multiplayer.ProgressManager.ReceiveProgress(progress))
                return;

            Main.Multiplayer.ProcessRecievedStat(playerName, progress);

            if (!progress.IsSnapshot)
                Main.Multiplayer.NotificationManager.DisplayProgressNotification(playerName, progress);
        }

        // Attack

        public void SendAttack(string hitPlayerName, AttackType attackType, byte damageAmount)
        {
            List<byte> bytes = new ();
            bytes.Add((byte)attackType);
            bytes.Add(damageAmount);
            bytes.AddRange(Encoding.UTF8.GetBytes(hitPlayerName));

            QueueMesssage(bytes.ToArray(), NetworkType.Attack);
        }

        private void ReceiveAttack(byte[] data)
        {
            int startIdx = ExtractNameFromData(data, out string attackerName);
            AttackType attackType = (AttackType)data[startIdx];
            byte damageAmount = data[startIdx + 1];
            string receiverName = Encoding.UTF8.GetString(data, startIdx + 2, data.Length - startIdx - 2);

            Main.Multiplayer.AttackManager.ReceiveAttack(attackerName, receiverName, attackType, damageAmount);
        }

        // Effect

        public void SendEffect(EffectType effectType)
        {
            var local = Core.Logic?.Penitent;
            var sword = local?.PenitentAttack?.CurrentPenitentWeapon as Gameplay.GameControllers.Penitent.Attack.PenitentSword;
            var renderer = sword?.SlashAnimator?.SpriteRenderer;
            if (renderer != null)
                ModLog.Info($"[CoopDiag][Effect TX] effect={effectType} layerId={renderer.sortingLayerID} layer={renderer.sortingLayerName} order={renderer.sortingOrder} flipX={renderer.flipX}");
            QueueMesssage(new byte[] { (byte)effectType }, NetworkType.Effect);
        }

        private const byte SwordSlashRed = 1 << 1;
        private const byte SwordSlashFlip = 1 << 2;
        private const byte SwordSlashSpeed = 1 << 5;
        private const byte SwordSlashSeek = 1 << 6;
        private const int SwordSlashFlags = SwordSlashRed | SwordSlashFlip | SwordSlashSpeed | SwordSlashSeek;

        public void SendSwordSlash(SwordTrail trail, int level, bool red, bool flipX, float startTime) =>
            QueueSwordSlash(trail, level, red, flipX, startTime, 0);

        internal void SendSwordSlash(SwordTrail trail, int level, bool red, bool flipX, float value, bool seek) =>
            QueueSwordSlash(trail, level, red, flipX, value, seek ? SwordSlashSeek : SwordSlashSpeed);

        private void QueueSwordSlash(SwordTrail trail, int level, bool red, bool flipX, float value, byte timing)
        {
            byte flags = (byte)((byte)trail | (red ? SwordSlashRed : 0) | (flipX ? SwordSlashFlip : 0) | timing);
            var data = new List<byte> { (byte)EffectType.SwordSlash, flags, (byte)Mathf.Clamp(level, 1, 255) };
            data.AddRange(BitConverter.GetBytes(value));
            QueueMesssage(data.ToArray(), NetworkType.Effect);
        }

        public void SendCrouchAttackSpeed(float speed)
        {
            var data = new List<byte> { (byte)EffectType.CrouchAttackSpeed };
            data.AddRange(BitConverter.GetBytes(speed));
            QueueMesssage(data.ToArray(), NetworkType.Effect);
        }

        public void SendCrouchAttackActive(bool active)
        {
            QueueMesssage(new byte[] { (byte)EffectType.CrouchAttackActive, active ? (byte)1 : (byte)0 }, NetworkType.Effect);
        }

        private void ReceiveEffect(byte[] data)
        {
            int startIdx = ExtractNameFromData(data, out string playerName);
            EffectType effectType = (EffectType)data[startIdx];

            if (effectType == EffectType.CrouchAttackActive)
            {
                if (data.Length != startIdx + 2 || data[startIdx + 1] > 1)
                    return;
                bool active = data[startIdx + 1] != 0;
                var player = Main.Multiplayer.OtherPlayerManager.FindActivePlayer(playerName);
                ModLog.Info($"[CoopDiag][Crouch active RX] player={playerName} active={active} received={player != null}");
                player?.SetCrouchAttackActive(active);
                return;
            }

            if (effectType == EffectType.CrouchAttackSpeed)
            {
                if (data.Length != startIdx + 5)
                    return;
                float speed = BitConverter.ToSingle(data, startIdx + 1);
                if (float.IsNaN(speed) || float.IsInfinity(speed))
                    return;
                var player = Main.Multiplayer.OtherPlayerManager.FindActivePlayer(playerName);
                ModLog.Info($"[CoopDiag][Crouch RX] player={playerName} speed={speed:F2} received={player != null}");
                player?.SetCrouchAttackSpeed(speed);
                return;
            }

            if (effectType == EffectType.SwordSlash)
            {
                if (data.Length != startIdx + 7)
                    return;
                byte flags = data[startIdx + 1];
                SwordTrail trail = (SwordTrail)(flags & ~SwordSlashFlags);
                bool hasSpeed = (flags & SwordSlashSpeed) != 0;
                bool explicitSeek = (flags & SwordSlashSeek) != 0;
                float value = BitConverter.ToSingle(data, startIdx + 3);
                if (hasSpeed ? explicitSeek || float.IsNaN(value) || float.IsInfinity(value) || value < 0f
                    : !(value >= 0f && value <= 1f))
                    return;

                bool red = (flags & SwordSlashRed) != 0;
                bool flipX = (flags & SwordSlashFlip) != 0;
                bool seek = explicitSeek || (!hasSpeed && value > 0f);
                var player = Main.Multiplayer.OtherPlayerManager.FindActivePlayer(playerName);
                ModLog.Info($"[CoopDiag][Sword RX] player={playerName} type={trail} level={data[startIdx + 2]} red={red} flipX={flipX} seek={seek} value={value:F3}");
                player?.OtherPlayerAttack?.PlaySwordSlash(trail, data[startIdx + 2], red, flipX,
                    hasSpeed ? 0f : value, seek, hasSpeed ? (float?)value : null);
                return;
            }
            var receiver = Main.Multiplayer.OtherPlayerManager.FindActivePlayer(playerName);
            var bodyRenderer = receiver?.GetComponent<SpriteRenderer>();
            ModLog.Info($"[CoopDiag][Effect RX] player={playerName} effect={effectType} bodyLayerId={bodyRenderer?.sortingLayerID} bodyOrder={bodyRenderer?.sortingOrder} received={receiver != null}");
            Main.Multiplayer.AttackManager.ReceiveEffect(playerName, effectType);
        }

    // Boss damage

    public void SendBossDamage(string scene, string bossId, float amount, bool wardenDefeated, string hitSound)
    {
        byte[] sceneBytes = Encoding.UTF8.GetBytes(scene ?? string.Empty);
        byte[] bossBytes = Encoding.UTF8.GetBytes(bossId ?? string.Empty);
        if (sceneBytes.Length > byte.MaxValue || bossBytes.Length > byte.MaxValue || amount <= 0)
            return;

        List<byte> bytes = new();
        bytes.Add((byte)sceneBytes.Length);
        bytes.AddRange(sceneBytes);
        bytes.Add((byte)bossBytes.Length);
        bytes.AddRange(bossBytes);
        bytes.AddRange(BitConverter.GetBytes(amount));
        var soundBytes = Encoding.UTF8.GetBytes(hitSound ?? string.Empty);
        if (wardenDefeated || (soundBytes.Length > 0 && soundBytes.Length <= byte.MaxValue))
        {
            bytes.Add(wardenDefeated ? (byte)1 : (byte)0);
            if (soundBytes.Length <= byte.MaxValue)
                bytes.AddRange(soundBytes);
        }
        QueueMesssage(bytes.ToArray(), NetworkType.BossDamage);
    }

    private void ReceiveBossDamage(byte[] data)
    {
        int startIdx = ExtractNameFromData(data, out string playerName);
        if (startIdx >= data.Length) return;

        int sceneLength = data[startIdx++];
        if (startIdx + sceneLength >= data.Length) return;
        string scene = Encoding.UTF8.GetString(data, startIdx, sceneLength);
        startIdx += sceneLength;

        int bossLength = data[startIdx++];
        int end = startIdx + bossLength + sizeof(float);
        if (end > data.Length || (end < data.Length && (data[end] > 1 || data.Length - end > 256)))
            return;

        string bossId = Encoding.UTF8.GetString(data, startIdx, bossLength);
        startIdx += bossLength;
        float amount = BitConverter.ToSingle(data, startIdx);
        bool terminal = end < data.Length && data[end] == 1;
        string sound = end + 1 < data.Length
            ? Encoding.UTF8.GetString(data, end + 1, data.Length - end - 1) : null;
        if (sound != null && !sound.StartsWith("event:/", System.StringComparison.OrdinalIgnoreCase))
            sound = null;
        Main.Multiplayer.BossSyncManager.ReceiveBossDamage(playerName, scene, bossId, amount, terminal, sound);
    }

    public void SendBossPlayerDamage(string targetName, string scene, string bossId, Hit hit, bool swordImpact = false)
    {
        if (swordImpact)
            bossId += SwordImpactSync.DamageSuffix;

        byte[] targetBytes = Encoding.UTF8.GetBytes(targetName ?? string.Empty);
        byte[] sceneBytes = Encoding.UTF8.GetBytes(scene ?? string.Empty);
        byte[] bossBytes = Encoding.UTF8.GetBytes(bossId ?? string.Empty);
        byte[] soundBytes = Encoding.UTF8.GetBytes(hit.HitSoundId ?? string.Empty);
        if (targetBytes.Length == 0 || targetBytes.Length > byte.MaxValue || sceneBytes.Length > byte.MaxValue ||
            bossBytes.Length > byte.MaxValue || soundBytes.Length > byte.MaxValue || hit.DamageAmount <= 0)
            return;

        List<byte> bytes = new();
        bytes.Add((byte)targetBytes.Length);
        bytes.AddRange(targetBytes);
        bytes.Add((byte)sceneBytes.Length);
        bytes.AddRange(sceneBytes);
        bytes.Add((byte)bossBytes.Length);
        bytes.AddRange(bossBytes);
        bytes.AddRange(BitConverter.GetBytes(hit.DamageAmount));
        bytes.AddRange(BitConverter.GetBytes((int)hit.DamageType));
        bytes.AddRange(BitConverter.GetBytes((int)hit.DamageElement));
        bytes.AddRange(BitConverter.GetBytes(hit.Force));
        byte flags = 0;
        if (hit.Unnavoidable) flags |= 1;
        if (hit.Unparriable) flags |= 2;
        if (hit.Unblockable) flags |= 4;
        if (hit.ThrowbackDirByOwnerPosition) flags |= 8;
        if (hit.DestroysProjectiles) flags |= 16;
        if (hit.DontSpawnBlood) flags |= 32;
        if (hit.forceGuardslide) flags |= 64;
        if (hit.CheckOrientationsForGuardslide) flags |= 128;
        bytes.Add(flags);
        bytes.Add((byte)soundBytes.Length);
        bytes.AddRange(soundBytes);
        QueueMesssage(bytes.ToArray(), NetworkType.BossPlayerDamage);
    }

    private void ReceiveBossPlayerDamage(byte[] data)
    {
        int index = ExtractNameFromData(data, out string senderName);
        if (!TryReadString(data, ref index, out string targetName) ||
            !TryReadString(data, ref index, out string scene) ||
            !TryReadString(data, ref index, out string bossId) ||
            index + sizeof(float) * 2 + sizeof(int) * 2 + 2 > data.Length)
            return;

        float amount = BitConverter.ToSingle(data, index); index += sizeof(float);
        var damageType = (DamageArea.DamageType)BitConverter.ToInt32(data, index); index += sizeof(int);
        var damageElement = (DamageArea.DamageElement)BitConverter.ToInt32(data, index); index += sizeof(int);
        float force = BitConverter.ToSingle(data, index); index += sizeof(float);
        byte flags = data[index++];
        if (!TryReadString(data, ref index, out string soundId) || index != data.Length)
            return;

        bool swordImpact = bossId.EndsWith(SwordImpactSync.DamageSuffix, StringComparison.Ordinal);
        if (swordImpact)
            bossId = bossId.Substring(0, bossId.Length - SwordImpactSync.DamageSuffix.Length);

        if (bossId.StartsWith(EnemySync.DamageIdPrefix, StringComparison.Ordinal))
        {
            EnemySync.ApplyPlayerHit(senderName, targetName, scene, bossId, new Hit
            {
                DamageAmount = amount,
                DamageType = damageType,
                DamageElement = damageElement,
                Force = force,
                Unnavoidable = (flags & 1) != 0,
                Unparriable = (flags & 2) != 0,
                Unblockable = (flags & 4) != 0,
                ThrowbackDirByOwnerPosition = (flags & 8) != 0,
                DontSpawnBlood = (flags & 32) != 0,
                HitSoundId = soundId
            }, swordImpact);
            return;
        }

        Main.Multiplayer.BossSyncManager.ReceiveBossPlayerDamage(senderName, targetName, scene, bossId,
            amount, damageType, damageElement, force, flags, soundId, swordImpact);
    }


    private static bool TryReadString(byte[] data, ref int index, out string value)
    {
        value = string.Empty;
        if (index >= data.Length)
            return false;
        int length = data[index++];
        if (index + length > data.Length)
            return false;
        value = Encoding.UTF8.GetString(data, index, length);
        index += length;
        return true;
    }

    public void SendBossFightStart(string scene, string bossId)
    {
        byte[] sceneBytes = Encoding.UTF8.GetBytes(scene ?? string.Empty);
        byte[] bossBytes = Encoding.UTF8.GetBytes(bossId ?? string.Empty);
        if (sceneBytes.Length == 0 || bossBytes.Length == 0 || sceneBytes.Length > byte.MaxValue || bossBytes.Length > byte.MaxValue)
            return;

        List<byte> bytes = new();
        bytes.Add((byte)sceneBytes.Length);
        bytes.AddRange(sceneBytes);
        bytes.Add((byte)bossBytes.Length);
        bytes.AddRange(bossBytes);
        QueueMesssage(bytes.ToArray(), NetworkType.BossFightStart);
    }

    public void SendBossFightRequest(string scene, string bossId)
    {
        byte[] bytes = CreateBossFightMessage(scene, bossId);
        if (bytes != null)
            QueueMesssage(bytes, NetworkType.BossFightRequest);
    }

    internal bool SendProjectile(ProjectilePacket packet)
    {
        if (!IsConnected) return false;
        var data = packet.Encode();
        if (data == null) return false;
        QueueMesssage(data, NetworkType.Projectile);
        return true;
    }

    internal void SendBossReadiness(BossReadyPacket packet) =>
        QueueMesssage(packet.Encode(), NetworkType.BossReadiness);

    public void SendBossBlockStart(string scene, string bossId)
    {
        byte[] bytes = CreateBossFightMessage(scene, bossId);
        if (bytes != null)
            QueueMesssage(bytes, NetworkType.BossBlockStart);
    }

    private void ReceiveBossBlockStart(byte[] data)
    {
        if (!TryReadBossFightMessage(data, out string playerName, out string scene, out string bossId))
            return;
        Main.Multiplayer.BossSyncManager.ReceiveBossBlockStart(playerName, scene, bossId);
    }

    public void SendBossIntroStart(string scene, string bossId)
    {
        SendBossIntroStart(scene, bossId, "ElderBrotherIntroDummy|TriggerIntro");
    }

    public void SendBossIntroStart(string scene, string bossId, string triggerId)
    {
        byte[] sceneBytes = Encoding.UTF8.GetBytes(scene ?? string.Empty);
        byte[] bossBytes = Encoding.UTF8.GetBytes(bossId ?? string.Empty);
        byte[] triggerBytes = Encoding.UTF8.GetBytes(triggerId ?? string.Empty);
        if (sceneBytes.Length == 0 || bossBytes.Length == 0 || triggerBytes.Length == 0 ||
            sceneBytes.Length > byte.MaxValue || bossBytes.Length > byte.MaxValue || triggerBytes.Length > byte.MaxValue)
            return;

        List<byte> bytes = new();
        bytes.Add((byte)sceneBytes.Length);
        bytes.AddRange(sceneBytes);
        bytes.Add((byte)bossBytes.Length);
        bytes.AddRange(bossBytes);
        bytes.Add((byte)triggerBytes.Length);
        bytes.AddRange(triggerBytes);
        QueueMesssage(bytes.ToArray(), NetworkType.BossIntroStart);
    }

    public void SendBossFightDenied(string scene, string bossId)
    {
        byte[] bytes = CreateBossFightMessage(scene, bossId);
        if (bytes != null)
            QueueMesssage(bytes, NetworkType.BossFightDenied);
    }

    internal void SendBreakable(BreakableMessage message, int epoch, string key, float reward = 0f, bool? flipX = null)
    {
        bool oriented = message == BreakableMessage.Commit && flipX.HasValue;
        List<byte> bytes = new() { (byte)(oriented ? BreakableMessage.CommitWithOrientation : message) };
        bytes.AddRange(BitConverter.GetBytes(epoch));
        if (message == BreakableMessage.Commit)
        {
            bytes.AddRange(BitConverter.GetBytes(reward));
            if (oriented)
                bytes.Add(flipX.Value ? (byte)1 : (byte)0);
        }
        bytes.AddRange(Encoding.UTF8.GetBytes(key));
        QueueMesssage(bytes.ToArray(), NetworkType.BreakableState);
    }

    private void ReceiveBreakable(byte[] data)
    {
        if (data.Length < 6)
            return;
        var message = (BreakableMessage)data[0];
        if (message == BreakableMessage.Reward)
        {
            if (data.Length == 9)
                Main.Multiplayer.BreakableSyncManager.ReceiveTears(BitConverter.ToSingle(data, 5));
            return;
        }
        int epoch = BitConverter.ToInt32(data, 1);
        int sceneLength = data[5];
        int keyOffset = 6 + sceneLength;
        bool? flipX = null;
        if (message == BreakableMessage.BrokenWithOrientation)
        {
            if (keyOffset >= data.Length || data[keyOffset] > 1)
                return;
            flipX = data[keyOffset++] != 0;
            message = BreakableMessage.Broken;
        }
        if (keyOffset > data.Length || data.Length - keyOffset > 1024)
            return;

        bool control = message == BreakableMessage.RoomReady || message == BreakableMessage.Reset;
        if (control != (keyOffset == data.Length) ||
            (message == BreakableMessage.Reset ? sceneLength != 0 : sceneLength == 0))
            return;

        string scene = Encoding.UTF8.GetString(data, 6, sceneLength);
        string key = Encoding.UTF8.GetString(data, keyOffset, data.Length - keyOffset);
        Main.Multiplayer.BreakableSyncManager.Receive(message, epoch, scene, key, flipX);
    }

    public void SendWorldReset(byte reason)
    {
        QueueMesssage(new byte[] { reason }, NetworkType.WorldReset);
    }

    public void SendPartyLifeState(bool isDead)
    {
        QueueMesssage(new byte[] { isDead ? (byte)1 : (byte)0 }, NetworkType.PartyLifeState);
    }

    private void ReceiveWorldReset(byte[] data)
    {
        if (data == null || data.Length < 3 || data[0] == 0 || data.Length != data[0] + 2 || data[data.Length - 1] > 1)
            return;

        string playerName = Encoding.UTF8.GetString(data, 1, data[0]);
        Main.Multiplayer.WorldResetManager.ReceiveWorldReset(playerName, data[data.Length - 1]);
    }

    private void ReceivePartyLifeState(byte[] data)
    {
        if (data == null || data.Length < 2 || data[0] == 0 || data.Length != data[0] + 2 || data[data.Length - 1] > 1)
            return;

        string playerName = Encoding.UTF8.GetString(data, 1, data[0]);
        Main.Multiplayer.WorldResetManager.ReceivePartyLifeState(playerName, data[data.Length - 1] == 1);
    }

    private static byte[] CreateBossFightMessage(string scene, string bossId)
    {
        byte[] sceneBytes = Encoding.UTF8.GetBytes(scene ?? string.Empty);
        byte[] bossBytes = Encoding.UTF8.GetBytes(bossId ?? string.Empty);
        if (sceneBytes.Length == 0 || bossBytes.Length == 0 || sceneBytes.Length > byte.MaxValue || bossBytes.Length > byte.MaxValue)
            return null;

        List<byte> bytes = new();
        bytes.Add((byte)sceneBytes.Length);
        bytes.AddRange(sceneBytes);
        bytes.Add((byte)bossBytes.Length);
        bytes.AddRange(bossBytes);
        return bytes.ToArray();
    }

    public void SendElderAction(string scene, string bossId, byte action, bool option)
    {
        var header = CreateBossFightMessage(scene, bossId);
        if (header == null) return;
        var packet = new List<byte>(header) { action, option ? (byte)1 : (byte)0 };
        QueueMesssage(packet.ToArray(), NetworkType.ElderAction);
    }

    // A separate ordered message: the host resolves the point after preparation.
    // Keep the original two-byte action intact, including for older clients.
    private const byte WardenAim = 0xff;

    internal void SendWardenAim(Vector3 origin, Vector3 aim)
    {
        if (!Main.Multiplayer.SteamSessionManager.IsHost) return;
        var header = CreateBossFightMessage(Protocol.WardenScene, Protocol.WardenBossId);
        if (header == null) return;
        var packet = new List<byte>(header) { WardenAim };
        packet.AddRange(BitConverter.GetBytes(origin.x));
        packet.AddRange(BitConverter.GetBytes(origin.y));
        packet.AddRange(BitConverter.GetBytes(origin.z));
        packet.AddRange(BitConverter.GetBytes(aim.x));
        packet.AddRange(BitConverter.GetBytes(aim.y));
        packet.AddRange(BitConverter.GetBytes(aim.z));
        QueueMesssage(packet.ToArray(), NetworkType.ElderAction);
    }

    private void ReceiveElderAction(byte[] data)
    {
        if (Main.Multiplayer.SteamSessionManager.IsHost || data.Length < 5) return;
        int index = ExtractNameFromData(data, out string sender);
        if (sender == Main.Multiplayer.PlayerName || !TryReadString(data, ref index, out string scene) ||
            !TryReadString(data, ref index, out string bossId)) return;
        if (scene == Protocol.WardenScene && bossId == Protocol.WardenBossId &&
            data.Length - index == 25 && data[index] == WardenAim)
        {
            var origin = new Vector3(BitConverter.ToSingle(data, index + 1),
                BitConverter.ToSingle(data, index + 5), BitConverter.ToSingle(data, index + 9));
            var aim = new Vector3(BitConverter.ToSingle(data, index + 13),
                BitConverter.ToSingle(data, index + 17), BitConverter.ToSingle(data, index + 21));
            BossSync.WardenJumpSync.Receive(origin, aim);
            return;
        }
        if (data.Length - index != 2) return;
        Main.Multiplayer.BossSyncManager.PlayElderAction(scene, bossId, data[index], data[index + 1] != 0);
    }

    internal void SendBossChoreography(string scene, string bossId, byte actor, int action, bool option,
        int seed = 0, string target = null, BossAttackAim? aim = null)
    {
        var header = CreateBossFightMessage(scene, bossId);
        if (header == null)
            return;
        var packet = new List<byte>(header) { actor };
        var targetBytes = Encoding.UTF8.GetBytes(target ?? string.Empty);
        if (targetBytes.Length > byte.MaxValue)
            return;
        packet.AddRange(BitConverter.GetBytes(action));
        packet.Add(option ? (byte)1 : (byte)0);
        packet.AddRange(BitConverter.GetBytes(seed));
        packet.Add((byte)targetBytes.Length);
        packet.AddRange(targetBytes);
        aim?.WriteTo(packet);
        QueueMesssage(packet.ToArray(), NetworkType.BossChoreography);
    }

    private void ReceiveBossChoreography(byte[] data)
    {
        if (Main.Multiplayer.SteamSessionManager.IsHost || data.Length < 16)
            return;
        int index = ExtractNameFromData(data, out string sender);
        if (sender == Main.Multiplayer.PlayerName || !TryReadString(data, ref index, out string scene) ||
            !TryReadString(data, ref index, out string bossId) || data.Length - index < 11 || data[index + 5] > 1)
            return;
        int targetOffset = index + 10;
        if (!TryReadString(data, ref targetOffset, out string target) ||
            !BossAttackAim.TryReadOptional(data, targetOffset, out var aim) || (aim.HasValue && data[index] > 1))
            return;
        BossSync.BossChoreographySync.Receive(scene, bossId, data[index], BitConverter.ToInt32(data, index + 1),
            data[index + 5] == 1, BitConverter.ToInt32(data, index + 6), target, aim);
    }

    private void ReceiveBossFightStart(byte[] data)
    {
        int index = ExtractNameFromData(data, out string playerName);
        if (index >= data.Length) return;

        int sceneLength = data[index++];
        if (sceneLength == 0 || index + sceneLength >= data.Length) return;
        string scene = Encoding.UTF8.GetString(data, index, sceneLength);
        index += sceneLength;

        int bossLength = data[index++];
        if (bossLength == 0 || index + bossLength != data.Length) return;
        string bossId = Encoding.UTF8.GetString(data, index, bossLength);
        Main.Multiplayer.BossSyncManager.ReceiveBossFightStart(playerName, scene, bossId);
    }

    private void ReceiveBossFightRequest(byte[] data)
    {
        if (!TryReadBossFightMessage(data, out string playerName, out string scene, out string bossId))
            return;
        Main.Multiplayer.BossSyncManager.ReceiveBossFightRequest(playerName, scene, bossId);
    }

    private void ReceiveBossIntroStart(byte[] data)
    {
        int index = ExtractNameFromData(data, out string playerName);
        if (!TryReadString(data, ref index, out string scene) || string.IsNullOrEmpty(scene) ||
            !TryReadString(data, ref index, out string bossId) || string.IsNullOrEmpty(bossId) ||
            !TryReadString(data, ref index, out string triggerId) || string.IsNullOrEmpty(triggerId) || index != data.Length)
            return;
        Main.Multiplayer.BossSyncManager.ReceiveBossIntroStart(playerName, scene, bossId, triggerId);
    }

    public void SendPlayerAudio(string eventName)
    {
        byte[] eventBytes = Encoding.UTF8.GetBytes(eventName ?? string.Empty);
        if (eventBytes.Length == 0 || eventBytes.Length > byte.MaxValue)
            return;

        List<byte> bytes = new() { (byte)eventBytes.Length };
        bytes.AddRange(eventBytes);
        QueueMesssage(bytes.ToArray(), NetworkType.PlayerAudio);
    }

    private void ReceivePlayerAudio(byte[] data)
    {
        int index = ExtractNameFromData(data, out string playerName);
        if (!TryReadString(data, ref index, out string eventName) || string.IsNullOrEmpty(eventName) || index != data.Length)
            return;

#if COOP_DEBUG_TOOLS
        long audioStart = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        Main.Multiplayer.PlayerAudioSyncManager.Receive(playerName, eventName);
#if COOP_DEBUG_TOOLS
        if (eventName.StartsWith(Protocol.RoomEnemyAudioPrefix, StringComparison.Ordinal))
        {
            CoopFrameTiming.EnemyAudioPackets++;
            CoopFrameTiming.EnemyAudioDispatch.Add(audioStart);
        }
        else
            CoopFrameTiming.OtherAudioDispatch.Add(audioStart);
#endif
    }

    public void SendProximityActivation(string scene, string triggerId)
    {
        byte[] sceneBytes = Encoding.UTF8.GetBytes(scene ?? string.Empty);
        byte[] triggerBytes = Encoding.UTF8.GetBytes(triggerId ?? string.Empty);
        if (sceneBytes.Length == 0 || triggerBytes.Length == 0 ||
            sceneBytes.Length > byte.MaxValue || triggerBytes.Length > byte.MaxValue)
            return;

        List<byte> bytes = new();
        bytes.Add((byte)sceneBytes.Length);
        bytes.AddRange(sceneBytes);
        bytes.Add((byte)triggerBytes.Length);
        bytes.AddRange(triggerBytes);
        QueueMesssage(bytes.ToArray(), NetworkType.ProximityActivation);
    }

    private void ReceiveProximityActivation(byte[] data)
    {
        int index = ExtractNameFromData(data, out string playerName);
        if (!TryReadString(data, ref index, out string scene) || string.IsNullOrEmpty(scene) ||
            !TryReadString(data, ref index, out string triggerId) || string.IsNullOrEmpty(triggerId) || index != data.Length)
            return;

        Main.Multiplayer.ProximityActivationSyncManager.Receive(playerName, scene, triggerId);
    }

    private void ReceiveBossFightDenied(byte[] data)
    {
        if (!TryReadBossFightMessage(data, out string playerName, out string scene, out string bossId))
            return;
        Main.Multiplayer.BossSyncManager.ReceiveBossFightDenied(playerName, scene, bossId);
    }

    private bool TryReadBossFightMessage(byte[] data, out string playerName, out string scene, out string bossId)
    {
        playerName = scene = bossId = string.Empty;
        if (data == null || data.Length < 3)
            return false;

        int index = ExtractNameFromData(data, out playerName);
        if (index >= data.Length)
            return false;

        int sceneLength = data[index++];
        if (sceneLength == 0 || index + sceneLength >= data.Length)
            return false;
        scene = Encoding.UTF8.GetString(data, index, sceneLength);
        index += sceneLength;

        int bossLength = data[index++];
        if (bossLength == 0 || index + bossLength != data.Length)
            return false;
        bossId = Encoding.UTF8.GetString(data, index, bossLength);
        return true;
    }

    public void SendBossState(string scene, string bossId, Vector3 position, Quaternion rotation,
        byte visual, int animationHash, float animationTime, float life, string targetName, float rate = 0f)
    {
        byte[] sceneBytes = Encoding.UTF8.GetBytes(scene ?? string.Empty);
        byte[] bossBytes = Encoding.UTF8.GetBytes(bossId ?? string.Empty);
        if (sceneBytes.Length == 0 || bossBytes.Length == 0 || sceneBytes.Length > byte.MaxValue || bossBytes.Length > byte.MaxValue)
            return;

        if (!BossSync.BossPlayback.ShouldSend(bossId, position, rotation, visual, animationHash,
            animationTime, life, targetName, rate)) return;
        List<byte> bytes = new();
        bytes.Add((byte)sceneBytes.Length);
        bytes.AddRange(sceneBytes);
        bytes.Add((byte)bossBytes.Length);
        bytes.AddRange(bossBytes);
        bytes.AddRange(BitConverter.GetBytes(position.x));
        bytes.AddRange(BitConverter.GetBytes(position.y));
        bytes.AddRange(BitConverter.GetBytes(position.z));
        // Reuse eight bytes of the old quaternion for capture time and cycle rate.
        bytes.AddRange(BitConverter.GetBytes((short)Mathf.RoundToInt(rotation.x * 32767f)));
        bytes.AddRange(BitConverter.GetBytes((short)Mathf.RoundToInt(rotation.y * 32767f)));
        bytes.AddRange(BitConverter.GetBytes((short)Mathf.RoundToInt(rotation.z * 32767f)));
        bytes.AddRange(BitConverter.GetBytes((short)Mathf.RoundToInt(rotation.w * 32767f)));
        bytes.Add(visual);
        bytes.AddRange(BitConverter.GetBytes(animationHash));
        bytes.AddRange(BitConverter.GetBytes(animationTime));
        bytes.AddRange(BitConverter.GetBytes(life));
        bytes.AddRange(BitConverter.GetBytes(Time.unscaledTime));
        bytes.AddRange(BitConverter.GetBytes(rate));
        bytes.AddRange(Encoding.UTF8.GetBytes(targetName ?? string.Empty));
        QueueMesssage(bytes.ToArray(), NetworkType.BossState);
    }

    private void ReceiveBossState(byte[] data)
    {
        int index = ExtractNameFromData(data, out string playerName);
        if (index >= data.Length) return;

        int sceneLength = data[index++];
        if (sceneLength == 0 || index + sceneLength >= data.Length) return;
        string scene = Encoding.UTF8.GetString(data, index, sceneLength);
        index += sceneLength;

        int bossLength = data[index++];
        // Position, rotation, visual flags, Animator state, and current life.
        if (bossLength == 0 || index + bossLength + Protocol.BossPoseBytes > data.Length) return;
        string bossId = Encoding.UTF8.GetString(data, index, bossLength);
        index += bossLength;

        Vector3 position = new(
            BitConverter.ToSingle(data, index),
            BitConverter.ToSingle(data, index + 4),
            BitConverter.ToSingle(data, index + 8));
        index += 12;
        Quaternion rotation = new(
            BitConverter.ToInt16(data, index) / 32767f,
            BitConverter.ToInt16(data, index + 2) / 32767f,
            BitConverter.ToInt16(data, index + 4) / 32767f,
            BitConverter.ToInt16(data, index + 6) / 32767f);
        index += 8;
        byte visual = data[index++];
        int animationHash = BitConverter.ToInt32(data, index);
        index += 4;
        float animationTime = BitConverter.ToSingle(data, index);
        index += 4;
        float life = BitConverter.ToSingle(data, index);
        index += 4;
        float stamp = BitConverter.ToSingle(data, index);
        float rate = BitConverter.ToSingle(data, index + 4);
        index += 8;
        if (!(stamp >= 0f && stamp < float.MaxValue) || !(rate >= -100f && rate <= 100f) ||
            !(Quaternion.Dot(rotation, rotation) > 0.5f && Quaternion.Dot(rotation, rotation) < 1.5f))
            return;
        float inv = 1f / Mathf.Sqrt(Quaternion.Dot(rotation, rotation));
        rotation = new Quaternion(rotation.x * inv, rotation.y * inv, rotation.z * inv, rotation.w * inv);
        string targetName = index < data.Length
            ? Encoding.UTF8.GetString(data, index, data.Length - index)
            : null;

        if (float.IsNaN(position.x) || float.IsNaN(position.y) || float.IsNaN(position.z) ||
            float.IsInfinity(position.x) || float.IsInfinity(position.y) || float.IsInfinity(position.z) ||
            float.IsNaN(animationTime) || float.IsInfinity(animationTime) || float.IsNaN(life) || float.IsInfinity(life))
            return;

        Main.Multiplayer.BossSyncManager.ReceiveBossState(
            playerName, scene, bossId, position, rotation, visual, animationHash, animationTime, life, targetName, stamp, rate);
    }

        // Ping

        public void SendPing(float time, ushort ping)
        {
            var bytes = new List<byte>();
            bytes.AddRange(BitConverter.GetBytes(time));
            bytes.AddRange(BitConverter.GetBytes(ping));

            QueueMesssage(bytes.ToArray(), NetworkType.Ping);
        }

        private void ReceivePing(byte[] data)
        {
            if (data.Length < 4) return;
            float time = BitConverter.ToSingle(data, 0);

            int idx = 4;
            while (idx < data.Length)
            {
                byte length = data[idx];
                if (length == 0 || data.Length - idx < length + 3) return;
                string name = Encoding.UTF8.GetString(data, idx + 1, length);
                ushort ping = BitConverter.ToUInt16(data, idx + 1 + length);
                idx += 1 + length + 2;

                Main.Multiplayer.OtherPlayerManager.ReceivePing(name, ping);
            }

            Main.Multiplayer.PingManager.ReceivePing(time);
        }

        // Maybe replace name with entire ConnectInfo
        public delegate void ConnectDelegate(bool success, RefusalType refusal);
        public event ConnectDelegate OnConnect;

    }
}
