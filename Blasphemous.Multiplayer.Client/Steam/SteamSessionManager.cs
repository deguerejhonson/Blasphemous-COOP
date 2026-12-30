using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Client.InputValidation;
using Blasphemous.Multiplayer.Client.ProgressSync;
using Blasphemous.Multiplayer.Common;
using Blasphemous.Multiplayer.Server;
using CreativeSpore.SmartColliders;
using Gameplay.UI.Widgets;
using SimpleTCP;
using Steamworks;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Sockets;
using UnityEngine;
using Core = Framework.Managers.Core;
using EmbeddedRoomServer = Blasphemous.Multiplayer.Server.Server;

namespace Blasphemous.Multiplayer.Client.Steam
{
    /// <summary>
    /// Steam lobby and P2P bridge with separate reliable and motion channels.
    /// </summary>
    public class SteamSessionManager
    {
        private const string SpawnLobbyKey = "coop_spawn";
        private const float SpawnUpdateInterval = 0.25f;
        private const float ArrivalTimeout = 35f;
        private Callback<GameLobbyJoinRequested_t> _joinRequested;
        private Callback<LobbyInvite_t> _inviteReceived;
        private Callback<GameOverlayActivated_t> _overlayChanged;
        private Callback<LobbyEnter_t> _lobbyEntered;
        private Callback<P2PSessionRequest_t> _sessionRequest;
        private Callback<LobbyChatUpdate_t> _lobbyChatUpdate;
        private CallResult<LobbyCreated_t> _lobbyCreated;

        private readonly Dictionary<ulong, SimpleTcpClient> _hostPeers = new();
        private readonly Dictionary<ulong, SteamPeerTraffic> _traffic = new();
        private SteamPeerTraffic _toHost = new(false);
        private CSteamID _lobbyId;
        private CSteamID _hostId;
        private CSteamID _requestedLobby;
        private CSteamID _pendingInvite;
        private CSteamID _receivedInvite;
        private CSteamID _shortcutInviteLobby;
        private CSteamID _inviteAfterHosting;
        private bool _overlayOpen;
        private bool _creatingLobby;
        private bool _acceptCreatedLobby;
        private EmbeddedRoomServer _embeddedServer;
        private bool _isHost;
        private bool _inLobby;
        private bool _callbacksLoaded;
        private bool _launchLobbyChecked;
        private string _playerName = string.Empty;
        private string _password = string.Empty;
        private byte _team = 1;
        private float _nextSpawnUpdate;
        private float _arrivalDeadline;
    private bool _arrivalRoomPrepared;
        private string _publishedSpawn;

        public bool IsInLobby => _inLobby;
        public bool IsHost => _inLobby && _isHost;
        internal ulong HostSteamId => _hostId.m_SteamID;

        public SteamSessionManager()
        {
            EnsureCallbacks();
        }

        private void EnsureCallbacks()
        {
            if (_callbacksLoaded || !SteamManager.Initialized)
                return;

            _joinRequested = Callback<GameLobbyJoinRequested_t>.Create(OnJoinRequested);
            _inviteReceived = Callback<LobbyInvite_t>.Create(OnLobbyInvited);
            _overlayChanged = Callback<GameOverlayActivated_t>.Create(OnOverlayChanged);
            _lobbyEntered = Callback<LobbyEnter_t>.Create(OnLobbyEntered);
            _sessionRequest = Callback<P2PSessionRequest_t>.Create(OnP2PSessionRequest);
            _lobbyChatUpdate = Callback<LobbyChatUpdate_t>.Create(OnLobbyChatUpdate);
            _lobbyCreated = CallResult<LobbyCreated_t>.Create(OnLobbyCreated);
            _callbacksLoaded = true;
            ModLog.Info("Steam lobby callbacks ready");
        }

        public void Host(string playerName, string password, byte team)
        {
            EnsureCallbacks();
            if (!_callbacksLoaded)
            {
                Main.Multiplayer.NetworkManager.ReportConnectFailure();
                Main.Multiplayer.NotificationManager.DisplayNotification("Steam is not ready");
                return;
            }

            _playerName = playerName;
            _password = password;
            _team = team;
            if (_creatingLobby || !Main.Multiplayer.CanStartCoop)
            {
                Main.Multiplayer.NetworkManager.ReportConnectFailure();
                return;
            }

            _pendingInvite = CSteamID.Nil;
            _creatingLobby = _acceptCreatedLobby = true;
            _isHost = true;
            SteamAPICall_t creation = SteamMatchmaking.CreateLobby(ELobbyType.k_ELobbyTypeFriendsOnly, 4);
            if (creation == SteamAPICall_t.Invalid)
            {
                _creatingLobby = _acceptCreatedLobby = _isHost = false;
                _inviteAfterHosting = CSteamID.Nil;
                Main.Multiplayer.NetworkManager.ReportConnectFailure();
                Main.Multiplayer.NotificationManager.DisplayNotification("Steam could not open the co-op lobby.");
                return;
            }
            _lobbyCreated.Set(creation, OnLobbyCreated);
        }

        public void PrepareJoinByInvite(string playerName, string password, byte team)
        {
            EnsureCallbacks();
            if (!_callbacksLoaded)
            {
                Main.Multiplayer.NetworkManager.ReportConnectFailure();
                Main.Multiplayer.NotificationManager.DisplayNotification("Steam is not ready");
                return;
            }

            _playerName = playerName;
            _password = password;
            _team = team;
            _isHost = false;
            SteamFriends.ActivateGameOverlay("Friends");
            Main.Multiplayer.NotificationManager.DisplayNotification("Accept a Blasphemous co-op invite in Steam");
        }

        public void OpenInviteDialog()
        {
            if (_inLobby && _isHost)
                SteamFriends.ActivateGameOverlayInviteDialog(_lobbyId);
        }

        internal bool IsSteamFriend(ulong id)
        {
            EnsureCallbacks();
            var friend = new CSteamID(id);
            return _callbacksLoaded && friend.IsValid() &&
                SteamFriends.HasFriend(friend, EFriendFlags.k_EFriendFlagImmediate);
        }

        internal ulong GetInviteFriend()
        {
            string configured = Main.Multiplayer.config.steamInviteFriend;
            return ulong.TryParse(configured, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) ? id : 0;
        }

        private void OnOverlayChanged(GameOverlayActivated_t overlay) => _overlayOpen = overlay.m_bActive != 0;

        private void OnLobbyInvited(LobbyInvite_t invite)
        {
            var lobby = new CSteamID(invite.m_ulSteamIDLobby);
            if (_inLobby || !lobby.IsValid() || !new CGameID(invite.m_ulGameID).AppID().Equals(SteamUtils.GetAppID()) ||
                !IsSteamFriend(invite.m_ulSteamIDUser))
                return;
            _receivedInvite = lobby;
            string friend = SteamFriends.GetFriendPersonaName(new CSteamID(invite.m_ulSteamIDUser));
            Main.Multiplayer?.NotificationManager?.DisplayNotification($"Invite from {friend}. Press F10 to join.");
        }

        private void UpdateSessionShortcuts()
        {
            if (_overlayOpen || !Application.isFocused || ConsoleWidget.Instance?.IsEnabled() == true)
                return;

            if (Input.GetKeyDown(KeyCode.F11) && Main.Multiplayer.NetworkManager.IsConnected)
            {
                Main.Multiplayer.NetworkManager.Disconnect();
                return;
            }

            if (!_callbacksLoaded)
                return;
            if (Input.GetKeyDown(KeyCode.F9))
                HostAndInviteFriend();
            if (!Input.GetKeyDown(KeyCode.F10) || _inLobby || _creatingLobby ||
                _requestedLobby != CSteamID.Nil || _pendingInvite != CSteamID.Nil)
                return;
            if (_receivedInvite == CSteamID.Nil)
            {
                Main.Multiplayer.NotificationManager.DisplayNotification("No pending Steam invites.");
                return;
            }

            CSteamID lobby = _receivedInvite;
            _receivedInvite = CSteamID.Nil;
            _shortcutInviteLobby = lobby;
            RequestJoin(lobby);
        }

        private void HostAndInviteFriend()
        {
            var multiplayer = Main.Multiplayer;
            if (_inviteAfterHosting != CSteamID.Nil || _creatingLobby || _requestedLobby != CSteamID.Nil ||
                _pendingInvite != CSteamID.Nil || (!IsHost && (_inLobby || multiplayer.NetworkManager.HasConnection)))
                return;

            ulong id = GetInviteFriend();
            if (!IsSteamFriend(id))
            {
                multiplayer.NotificationManager.DisplayNotification("Set your friend with multiplayer invitefriend <SteamID64>.");
                return;
            }

            var friend = new CSteamID(id);
            if (IsHost)
            {
                _inviteAfterHosting = friend;
                return;
            }
            if (!multiplayer.CanStartCoop)
            {
                multiplayer.NotificationManager.DisplayNotification("Load a save and wait for the Penitent to be ready before hosting.");
                return;
            }

            var saved = multiplayer.LastConnectionInfo;
            var validator = new StandardValidator();
            string playerName = validator.IsPlayerValid(saved.PlayerName) ? saved.PlayerName :
                validator.CleanPlayer(SteamFriends.GetPersonaName()).Trim();
            if (string.IsNullOrEmpty(playerName))
                playerName = "Penitent";
            if (!validator.IsPasswordValid(saved.Password))
            {
                multiplayer.NotificationManager.DisplayNotification("The saved password is invalid. Change it in the co-op menu.");
                return;
            }

            _inviteAfterHosting = friend;
            Host(playerName, saved.Password ?? string.Empty, (byte)validator.CleanTeam(saved.TeamNumber));
        }

        private void SendQueuedInvite()
        {
            if (_inviteAfterHosting == CSteamID.Nil || _creatingLobby || !Main.Multiplayer.NetworkManager.IsConnected)
                return;

            CSteamID friend = _inviteAfterHosting;
            _inviteAfterHosting = CSteamID.Nil;
            if (IsLobbyMember(friend))
            {
                Main.Multiplayer.NotificationManager.DisplayNotification("Your friend is already in the lobby.");
                return;
            }
            bool sent = SteamMatchmaking.InviteUserToLobby(_lobbyId, friend);
            Main.Multiplayer.NotificationManager.DisplayNotification(sent
                ? $"Invite sent to {SteamFriends.GetFriendPersonaName(friend)}."
                : "Steam could not send the invite.");
        }

        public void SendToHost(byte[] data)
        {
            if (!_inLobby || _isHost || data == null || data.Length == 0)
                return;

            _toHost.Push(data);
            if (!_toHost.Flush(_hostId)) FailGuestTransport();
        }

        public void CloseClientP2P()
        {
            if (_inLobby && !_isHost && _hostId != CSteamID.Nil)
                SteamNetworking.CloseP2PSessionWithUser(_hostId);
        }

        public void Update()
        {
            EnsureCallbacks();
            UpdateSessionShortcuts();
            if (_callbacksLoaded && _pendingInvite != CSteamID.Nil)
                RequestJoin(_pendingInvite);
            TryJoinLaunchLobby();
            if (!_inLobby) return;

            if (_isHost)
            {
                PublishSpawn();
                SendQueuedInvite();
            }
            else if (Main.Multiplayer.NetworkManager.IsArriving)
                UpdateGuestArrival();

            if (!_inLobby)
                return;

            Pump(SteamPeerTraffic.Control);
            if (!_inLobby) return;
            Pump(SteamPeerTraffic.Motion);
            if (!_inLobby) return;
            if (!_isHost)
            {
                if (!_toHost.Flush(_hostId)) FailGuestTransport();
                return;
            }
            foreach (var id in new List<ulong>(_traffic.Keys))
            {
                var member = new CSteamID(id);
                if (!IsLobbyMember(member) || !_traffic.TryGetValue(id, out var traffic)) continue;
                if (traffic.Flush(member)) continue;
                ModLog.Error("[CoopPing] Reliable relay queue full. Closing the affected connection.");
                // Reserved transport-level close, outside the server protocol.
                if (!SteamNetworking.SendP2PPacket(member, new byte[] { 0, 0, 255 }, 3,
                    EP2PSend.k_EP2PSendReliable, SteamPeerTraffic.Control))
                    ModLog.Warn("[CoopPing] Steam rejected the relay close notification");
                RemovePeer(id);
            }
        }

        private void FailGuestTransport()
        {
            ModLog.Error("[CoopPing] Reliable queue full. Leaving the co-op session.");
            Main.Multiplayer.NetworkManager.Disconnect();
        }

        private void Pump(int channel)
        {
            int budget = channel == SteamPeerTraffic.Motion ? 256 : 512;
            while (_inLobby && budget-- > 0 && SteamNetworking.IsP2PPacketAvailable(out uint packetSize, channel))
            {
                if (packetSize == 0 || packetSize > 1024 * 1024)
                {
                    ModLog.Warn("Ignored invalid Steam packet size " + packetSize);
                    break;
                }
                var packet = new byte[packetSize];
                if (!SteamNetworking.ReadP2PPacket(packet, packetSize, out uint bytesRead, out CSteamID sender, channel))
                    break;
                if (bytesRead != packet.Length) Array.Resize(ref packet, (int)bytesRead);
                if (_isHost)
                    RelayClientPacket(sender, packet, channel);
                else if (sender == _hostId)
                {
                    if (channel == SteamPeerTraffic.Control && packet.Length == 3 &&
                        packet[0] == 0 && packet[1] == 0 && packet[2] == 255)
                    {
                        FailGuestTransport();
                        return;
                    }
                    var frames = _toHost.Accept(packet, channel);
                    if (frames != null) Main.Multiplayer.NetworkManager.ReceiveP2PData(frames);
                }
            }
        }

        public void LeaveSession()
        {
            _nextSpawnUpdate = 0f;
            _arrivalDeadline = 0f;
            _publishedSpawn = null;
            _pendingInvite = CSteamID.Nil;
            _requestedLobby = CSteamID.Nil;
            _shortcutInviteLobby = CSteamID.Nil;
            _inviteAfterHosting = CSteamID.Nil;
            _acceptCreatedLobby = false;

            if (!_inLobby && _embeddedServer == null && _hostPeers.Count == 0)
                return;

            foreach (SimpleTcpClient peer in _hostPeers.Values)
            {
                try { peer.Disconnect(); }
                catch (Exception closeError) { ModLog.Warn("Failed to close a Steam relay connection: " + closeError.Message); }
            }
            _hostPeers.Clear();
            _traffic.Clear();
            _toHost = new SteamPeerTraffic(false);

            if (_embeddedServer != null)
            {
                _embeddedServer.Stop();
                _embeddedServer = null;
            }

            if (_inLobby)
                SteamMatchmaking.LeaveLobby(_lobbyId);

            _inLobby = false;
            _isHost = false;
            _lobbyId = CSteamID.Nil;
            _hostId = CSteamID.Nil;
        }

        private void OnLobbyCreated(LobbyCreated_t result, bool ioFailure)
        {
            _creatingLobby = false;
            bool accept = _acceptCreatedLobby && Main.Multiplayer.CanStartCoop;
            _acceptCreatedLobby = false;
            if (!accept)
            {
                _inviteAfterHosting = CSteamID.Nil;
                if (!ioFailure && result.m_eResult == EResult.k_EResultOK)
                    SteamMatchmaking.LeaveLobby(new CSteamID(result.m_ulSteamIDLobby));
                return;
            }

            if (ioFailure || result.m_eResult != EResult.k_EResultOK)
            {
                ModLog.Error("Steam lobby creation failed: " + result.m_eResult);
                _inviteAfterHosting = CSteamID.Nil;
                _isHost = false;
                Main.Multiplayer.NetworkManager.ReportConnectFailure();
                return;
            }

            _lobbyId = new CSteamID(result.m_ulSteamIDLobby);
            if (!_inLobby)
                _requestedLobby = _lobbyId;
            SteamMatchmaking.SetLobbyData(_lobbyId, "game", "BlasphemousCoop");
            SteamMatchmaking.SetLobbyData(_lobbyId, "protocol", Protocol.NetworkVersion.ToString(CultureInfo.InvariantCulture));
            SteamMatchmaking.SetLobbyMemberLimit(_lobbyId, 4);
            ModLog.Info("Created Steam co-op lobby " + result.m_ulSteamIDLobby);
        }

        internal void CancelInviteJoin()
        {
            _pendingInvite = CSteamID.Nil;
            _shortcutInviteLobby = CSteamID.Nil;
            if (_creatingLobby || _isHost)
                return;

            _requestedLobby = CSteamID.Nil;
            var network = Main.Multiplayer.NetworkManager;
            if (_inLobby && !network.IsConnected)
            {
                if (network.HasConnection)
                    network.Disconnect();
                else
                    LeaveSession();
            }
        }

        private void OnJoinRequested(GameLobbyJoinRequested_t request)
        {
            if (_receivedInvite == request.m_steamIDLobby)
                _receivedInvite = CSteamID.Nil;
            RequestJoin(request.m_steamIDLobby);
        }

        private void TryJoinLaunchLobby()
        {
            if (_launchLobbyChecked || !_callbacksLoaded || !Main.Multiplayer.CanStartCoop) return;
            _launchLobbyChecked = true;

            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i + 1 < args.Length; i++)
            {
                if (args[i] == "+connect_lobby" && ulong.TryParse(args[i + 1], out ulong lobbyId))
                {
                    RequestJoin(new CSteamID(lobbyId));
                    return;
                }
            }
        }

        private void RequestJoin(CSteamID lobby)
        {
            if (lobby == CSteamID.Nil || _creatingLobby || _inLobby || _requestedLobby != CSteamID.Nil)
                return;

            if (!Main.Multiplayer.CanStartCoop)
            {
                if (_pendingInvite != lobby)
                    ModLog.Info("[CoopSteam] Invite accepted; waiting for gameplay to be ready");
                _pendingInvite = lobby;
                return;
            }

            if (_pendingInvite == lobby)
                ModLog.Info("[CoopSteam] Gameplay ready; joining from the accepted invite");
            _pendingInvite = CSteamID.Nil;
            LoadSavedJoinDetails();
            _requestedLobby = lobby;
            _isHost = false;
            if (SteamMatchmaking.JoinLobby(lobby) == SteamAPICall_t.Invalid)
            {
                _requestedLobby = CSteamID.Nil;
                _shortcutInviteLobby = CSteamID.Nil;
                Main.Multiplayer.NetworkManager.ReportConnectFailure();
            }
        }

        private void LoadSavedJoinDetails()
        {
            if (!string.IsNullOrEmpty(_playerName)) return;
            var saved = Main.Multiplayer.LastConnectionInfo;
            _playerName = string.IsNullOrEmpty(saved.PlayerName)
                ? SteamFriends.GetPersonaName()
                : saved.PlayerName;
            _password = saved.Password;
            _team = 1;
        }

        private void OnLobbyEntered(LobbyEnter_t result)
        {
            var lobby = new CSteamID(result.m_ulSteamIDLobby);
            bool entered = result.m_EChatRoomEnterResponse == (uint)EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess;
            if (_inLobby && lobby == _lobbyId)
                return;

            bool enteringHostedLobby = _creatingLobby && _acceptCreatedLobby && entered &&
                SteamMatchmaking.GetLobbyOwner(lobby) == SteamUser.GetSteamID();
            bool requested = _requestedLobby != CSteamID.Nil && lobby == _requestedLobby;
            if (!requested && !enteringHostedLobby)
            {
                if (entered)
                    SteamMatchmaking.LeaveLobby(lobby);
                return;
            }

            _requestedLobby = CSteamID.Nil;
            if (!entered)
            {
                _shortcutInviteLobby = CSteamID.Nil;
                _inviteAfterHosting = CSteamID.Nil;
                ModLog.Error("Could not join Steam lobby: " + result.m_EChatRoomEnterResponse);
                Main.Multiplayer.NetworkManager.ReportConnectFailure();
                return;
            }

            if (!Main.Multiplayer.CanStartCoop)
            {
                SteamMatchmaking.LeaveLobby(lobby);
                if (!_isHost)
                    RequestJoin(lobby);
                return;
            }

            if (_shortcutInviteLobby == lobby)
            {
                _shortcutInviteLobby = CSteamID.Nil;
                if (SteamMatchmaking.GetLobbyData(lobby, "game") != "BlasphemousCoop")
                {
                    SteamMatchmaking.LeaveLobby(lobby);
                    Main.Multiplayer.NetworkManager.ReportConnectFailure();
                    Main.Multiplayer.NotificationManager.DisplayNotification("This invite is for a different game or mod.");
                    return;
                }
            }
            _lobbyId = new CSteamID(result.m_ulSteamIDLobby);
            _toHost = new SteamPeerTraffic(false);
            _hostId = SteamMatchmaking.GetLobbyOwner(_lobbyId);
            _inLobby = true;
            _isHost = _hostId == SteamUser.GetSteamID();

            if (_isHost)
            {
                _embeddedServer = new EmbeddedRoomServer(4, _password, true);
                if (!_embeddedServer.Start(Protocol.DEFAULT_PORT))
                {
                    ModLog.Error("Could not start the in-game co-op relay on port " + Protocol.DEFAULT_PORT);
                    Main.Multiplayer.NetworkManager.ReportConnectFailure();
                    LeaveSession();
                    return;
                }

                if (!Main.Multiplayer.NetworkManager.Connect("127.0.0.1", Protocol.DEFAULT_PORT,
                    "steam-lobby", _playerName, _password, _team))
                {
                    LeaveSession();
                    return;
                }
                Main.Multiplayer.NotificationManager.DisplayNotification("Steam co-op lobby hosted");
            }
            else
            {
                if (!Main.Multiplayer.NetworkManager.ConnectSteam(_hostId, "steam-lobby", _playerName, _password, _team))
                {
                    LeaveSession();
                    Main.Multiplayer.NetworkManager.ReportConnectFailure();
                    return;
                }
                Main.Multiplayer.NotificationManager.DisplayNotification("Joining Steam co-op lobby");
            }
        }

        internal void BeginGuestArrival()
        {
            _nextSpawnUpdate = 0f;
            _arrivalDeadline = Time.realtimeSinceStartup + ArrivalTimeout;
        _arrivalRoomPrepared = false;
        Main.Multiplayer.NetworkManager.RequestWorldBaseline();
            ModLog.Info("[CoopSteam] Guest authenticated; waiting for the host's spawn position");
        }

        private static bool CanPlacePlayer()
        {
            return Main.Multiplayer.CanStartCoop && Core.LevelManager?.InsideChangeLevel == false &&
                Core.UI?.Fade?.IsActive != true;
        }

        private void PublishSpawn()
        {
            float now = Time.realtimeSinceStartup;
            if (now < _nextSpawnUpdate)
                return;
            _nextSpawnUpdate = now + SpawnUpdateInterval;

            string spawn = "-";
            if (Main.Multiplayer.NetworkManager.IsConnected && CanPlacePlayer())
            {
                var penitent = Core.Logic.Penitent;
                if (penitent.PlatformCharacterController != null && penitent.PlatformCharacterController.IsGrounded)
                {
                    Vector3 position = penitent.transform.position;
                    spawn = string.Format(CultureInfo.InvariantCulture, "{0}/{1:R}/{2:R}",
                        Core.LevelManager.currentLevel.LevelName, position.x, position.y);
                }
            }

            if (spawn != _publishedSpawn && SteamMatchmaking.SetLobbyData(_lobbyId, SpawnLobbyKey, spawn))
                _publishedSpawn = spawn;
        }

        private void UpdateGuestArrival()
        {
            var network = Main.Multiplayer.NetworkManager;
            float now = Time.realtimeSinceStartup;
            if (now >= _arrivalDeadline)
            {
                ModLog.Warn("[CoopSteam] Guest arrival timed out without a safe host spawn");
                network.Disconnect();
                network.ReportConnectFailure();
                return;
            }

            network.RequestWorldBaseline();
            if (now < _nextSpawnUpdate || !CanPlacePlayer() ||
                (!GuestWorldBaseline.Ready && !GuestWorldBaseline.HasPendingWorld))
                return;
            _nextSpawnUpdate = now + SpawnUpdateInterval;

            string[] spawn = SteamMatchmaking.GetLobbyData(_lobbyId, SpawnLobbyKey).Split('/');
            if (spawn.Length != 3 ||
                !float.TryParse(spawn[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float x) ||
                !float.TryParse(spawn[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float y) ||
                float.IsInfinity(x) || float.IsNaN(x) || float.IsInfinity(y) || float.IsNaN(y))
                return;

            var levelManager = Core.LevelManager;
            if (spawn[0] == "MainMenu" || !levelManager.DEBUG_GetAllLevelsName().Contains(spawn[0]))
                return;

            if (!GuestWorldBaseline.Ready && !GuestWorldBaseline.InstallPendingWorld())
            {
                if (!GuestWorldBaseline.HasPendingWorld)
                {
                    network.Disconnect();
                    network.ReportConnectFailure();
                }
                return;
            }

            if (!_arrivalRoomPrepared || levelManager.currentLevel.LevelName != spawn[0])
            {
                _arrivalRoomPrepared = true;
                levelManager.ChangeLevel(spawn[0], false, true, true, null);
                return;
            }

            var penitent = Core.Logic.Penitent;
            var collider = penitent.PlatformCharacterController?.GetComponent<SmartPlatformCollider>();
            Vector2 destination = new Vector2(x, y);
            if (collider == null || !HasGroundAt(collider, destination))
                return;

            penitent.Teleport(destination);
            ModLog.Info($"[CoopSteam] Guest spawned alongside the host in {spawn[0]}");
            GuestWorldBaseline.CompleteArrival();
            network.CompleteGuestArrival();
        }

        private static bool HasGroundAt(SmartPlatformCollider collider, Vector2 destination)
        {
            int layers = collider.LayerCollision | collider.OneWayCollisionDown;
            foreach (Vector3 point in collider.BottomCheckPoints)
            {
                Vector2 offset = collider.transform.TransformPoint(point) - collider.transform.position;
                RaycastHit2D hit = Physics2D.Raycast(destination + offset + Vector2.up * 0.15f,
                    Vector2.down, 0.4f, layers);
                if (hit.collider != null && !hit.collider.isTrigger)
                    return true;
            }
            return false;
        }

        private void OnP2PSessionRequest(P2PSessionRequest_t request)
        {
            if (_isHost && _inLobby && IsLobbyMember(request.m_steamIDRemote))
                SteamNetworking.AcceptP2PSessionWithUser(request.m_steamIDRemote);
        }

        private void OnLobbyChatUpdate(LobbyChatUpdate_t update)
        {
            if (!_inLobby) return;

            if (!_isHost && SteamMatchmaking.GetLobbyOwner(_lobbyId) != _hostId)
            {
                Main.Multiplayer.NotificationManager.DisplayNotification("The co-op host left the Steam lobby");
                Main.Multiplayer.NetworkManager.Disconnect();
                return;
            }
            if (!_isHost) return;

            ulong member = update.m_ulSteamIDUserChanged;
            if (member == 0 || IsLobbyMember(new CSteamID(member))) return;

            RemovePeer(member);
        }

        private void RemovePeer(ulong member)
        {
            _traffic.Remove(member);
            if (_hostPeers.TryGetValue(member, out SimpleTcpClient peer))
            {
                try { peer.Disconnect(); }
                catch (Exception closeError) { ModLog.Warn("Failed to close a Steam relay connection: " + closeError.Message); }
                _hostPeers.Remove(member);
            }
        }

        private void RelayClientPacket(CSteamID sender, byte[] packet, int channel)
        {
            if (sender == SteamUser.GetSteamID() || !IsLobbyMember(sender))
                return;

            if (!_hostPeers.TryGetValue(sender.m_SteamID, out SimpleTcpClient peer))
            {
                if (channel != SteamPeerTraffic.Control || packet.Length < 3 ||
                    packet[2] != (byte)Common.Enums.NetworkType.Intro) return;
                try
                {
                    peer = new SimpleTcpClient();
                    ulong peerId = sender.m_SteamID;
                    var traffic = new SteamPeerTraffic(true);
                    peer.DataReceived += (source, message) => traffic.Push(message.data);
                    peer.Connect("127.0.0.1", Protocol.DEFAULT_PORT);
                    peer.TcpClient.NoDelay = true;
                    _hostPeers.Add(peerId, peer);
                    _traffic.Add(peerId, traffic);
                }
                catch (SocketException exception)
                {
                    ModLog.Error("Failed to connect Steam guest to the local relay: " + exception.Message);
                    return;
                }
            }

            try
            {
                var frames = _traffic[sender.m_SteamID].Accept(packet, channel);
                if (frames != null) peer.Write(frames);
            }
            catch (Exception exception)
            {
                ModLog.Error("Failed to forward Steam guest packet: " + exception.Message);
                RemovePeer(sender.m_SteamID);
            }
        }

        private bool IsLobbyMember(CSteamID user)
        {
            if (!_inLobby || user == CSteamID.Nil) return false;
            int count = SteamMatchmaking.GetNumLobbyMembers(_lobbyId);
            for (int i = 0; i < count; i++)
            {
                if (SteamMatchmaking.GetLobbyMemberByIndex(_lobbyId, i) == user)
                    return true;
            }
            return false;
        }

    }
}
