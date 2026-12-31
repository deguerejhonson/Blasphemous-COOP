using Blasphemous.ModdingAPI;
using Framework.Managers;
using System.Collections.Generic;

namespace Blasphemous.Multiplayer.Client
{
    /// <summary>
    /// Mirrors only the world resets used by the game's Prie Dieu: regular
    /// enemy spawns. Breakables use the server-managed room state. Player progression
    /// are intentionally left to each local game.
    /// </summary>
    public class WorldResetManager
    {
        private readonly Dictionary<string, bool> _partyDeaths = new();
        private bool _localPlayerDead;
        internal bool PartyWipeConfirmed { get; private set; }

        internal bool HasConnectedTeammate()
        {
            foreach (Players.PlayerStatus player in Main.Multiplayer.OtherPlayerManager.AllConnectedPlayers)
                if (player != null && player.Team == Main.Multiplayer.PlayerTeam)
                    return true;
            return false;
        }

        public void Update()
        {
            if (!Main.Multiplayer.NetworkManager.IsConnected || !Main.Multiplayer.CurrentlyInLevel)
                return;

            var player = Core.Logic?.Penitent;
            if (player == null || Core.LevelManager?.InsideChangeLevel != false)
                return;

            if (player.Dead && !_localPlayerDead)
                OnLocalPlayerDied();
            else if (!player.Dead && _localPlayerDead)
                OnLocalPlayerRespawned();

            CheckForPartyWipe();
        }

        public void OnLocalPlayerDied()
        {
            if (!Main.Multiplayer.NetworkManager.IsConnected || _localPlayerDead)
                return;

            _localPlayerDead = true;
            Main.Multiplayer.NetworkManager.SendPartyLifeState(true);
            CheckForPartyWipe();
        }

        public void OnLocalPlayerRespawned()
        {
            if (!Main.Multiplayer.NetworkManager.IsConnected)
                return;

            _localPlayerDead = false;
            PartyWipeConfirmed = false;
            Main.Multiplayer.NetworkManager.SendPartyLifeState(false);
            ModLog.Info($"[CoopDeath] Respawn completed in {Core.LevelManager.currentLevel?.LevelName}");
        }

        public void OnLocalPrieDieuUsed()
        {
            if (Main.Multiplayer.NetworkManager.IsConnected)
            {
#if COOP_DEBUG_TOOLS
                Players.WallJumpRecovery.LogRest(local: true);
#endif
                Main.Multiplayer.NetworkManager.SendWorldReset(0);
            }
        }

        internal bool IsTeammateDead(string playerName) =>
            _partyDeaths.TryGetValue(playerName, out bool dead) && dead;

        internal void ForgetTeammate(string playerName) => _partyDeaths.Remove(playerName);

        public void ReceivePartyLifeState(string playerName, bool isDead)
        {
            if (playerName == Main.Multiplayer.PlayerName)
                return;

            if (isDead) BossSync.BossReadiness.Forget(playerName);
            _partyDeaths[playerName] = isDead;
            if (!isDead)
            {
                var players = Main.Multiplayer.OtherPlayerManager;
                var avatar = players.FindActivePlayer(playerName);
                if (avatar != null)
                    avatar.HandleRespawn();
                else if (players.FindConnectedPlayer(playerName) is Players.PlayerStatus status)
                    status.ExpositoGrabId = null;
            }
            CheckForPartyWipe();
        }

        public void ReceiveWorldReset(string playerName, byte reason)
        {
            if (playerName == Main.Multiplayer.PlayerName)
                return;

            if (reason == 1)
            {
                if (PartyWipeConfirmed || !_localPlayerDead)
                    return;

                ConfirmPartyWipe();
                return;
            }

#if COOP_DEBUG_TOOLS
            Players.WallJumpRecovery.LogRest(local: false);
#endif
            ModLog.Info($"Received shared world reset from {playerName} (reason {reason})");
        }

        public void Reset()
        {
            _partyDeaths.Clear();
            _localPlayerDead = false;
            PartyWipeConfirmed = false;
        }

        private void CheckForPartyWipe()
        {
            if (!Main.Multiplayer.NetworkManager.IsConnected || !Main.Multiplayer.SteamSessionManager.IsHost ||
                !_localPlayerDead || PartyWipeConfirmed)
                return;

            bool hasTeammate = false;
            foreach (Players.PlayerStatus player in Main.Multiplayer.OtherPlayerManager.AllConnectedPlayers)
            {
                if (player == null || player.Team != Main.Multiplayer.PlayerTeam)
                    continue;

                hasTeammate = true;
                if (!_partyDeaths.TryGetValue(player.Name, out bool isDead) || !isDead)
                    return;
            }

            if (!hasTeammate)
                return;

            ConfirmPartyWipe();
            Main.Multiplayer.NetworkManager.SendWorldReset(1);
        }

        private void ConfirmPartyWipe()
        {
            BossSync.BossReadiness.ClearRoom();
            PartyWipeConfirmed = true;
            ModLog.Info("[CoopDeath] Party wipe detected; the server will reset enemy rooms after respawn");
        }
    }
}
