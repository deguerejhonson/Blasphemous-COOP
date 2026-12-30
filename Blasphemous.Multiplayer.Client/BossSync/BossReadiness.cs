using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Common;
using Framework.Managers;
using Gameplay.GameControllers.Bosses.BossFight;
using System.Collections.Generic;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.BossSync;

// One host-issued ticket per participant and native milestone. No timeout starts a fight.
internal static class BossReadiness
{
    private sealed class Ticket
    {
        internal BossReadyPacket Packet;
        internal float NextSend;
        internal bool Confirmed;
    }

    private static readonly Dictionary<string, Ticket> Tickets = new();
    private static readonly HashSet<string> Reached = new();
    private static int _serial;
    private static string Room => Core.LevelManager?.currentLevel?.LevelName;
    private static bool Controls(string id) => id == RoomEncounter.ReadinessId
        ? EnemySync.IsEncounterExecutor : Main.Multiplayer.SteamSessionManager.IsHost;

    internal static void ClearSpecial()
    {
        if (Tickets.Count == 0) return;
        foreach (var item in new List<KeyValuePair<string, Ticket>>(Tickets))
            if (item.Value.Packet.Boss == RoomEncounter.ReadinessId) Tickets.Remove(item.Key);
    }

    private static string Key(string boss, BossReadyStage stage, string guest) =>
        ((byte)stage).ToString() + "/" + guest.Length + "/" + guest + "/" + boss;

    internal static void ClearRoom()
    {
        Tickets.Clear();
        Reached.Clear();
        // Keep the serial across reloads of the same room.
    }

    internal static void Forget(string guest)
    {
        if (Tickets.Count == 0) return;
        foreach (var entry in new List<KeyValuePair<string, Ticket>>(Tickets))
            if (entry.Value.Packet.Guest == guest)
                Tickets.Remove(entry.Key);
    }

    internal static bool LocalCombatReady(BossFightManager fight) => fight?.Boss != null &&
        Reached.Contains(Key(BossSyncManager.GetBossId(fight.Boss), BossReadyStage.Combat, Main.Multiplayer.PlayerName));

    // Called only at the original native gate for this encounter. The guest may
    // reach that gate before the host, including one-shot animation callbacks.
    internal static bool Check(BossFightManager fight, BossReadyStage stage = BossReadyStage.Combat)
    {
        if (fight?.Boss == null) return false;
        return Check(BossSyncManager.GetBossId(fight.Boss), stage);
    }

    internal static bool CheckSpecialEntrance() => Check(RoomEncounter.ReadinessId, BossReadyStage.Entrance);

    private static bool Check(string id, BossReadyStage stage)
    {
        var mp = Main.Multiplayer;
        if (!mp.NetworkManager.IsConnected) return true;
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(Room)) return false;
        if (!Controls(id))
        {
            Reached.Add(Key(id, stage, mp.PlayerName));
            return true;
        }
        bool all = true;
        foreach (var peer in mp.OtherPlayerManager.AllConnectedPlayers)
        {
            if (peer == null || peer.Team != mp.PlayerTeam || peer.Name == mp.PlayerName) continue;
            string key = Key(id, stage, peer.Name);
            if (peer.CurrentScene != Room || peer.IsWatchingOtherRoom || mp.WorldResetManager.IsTeammateDead(peer.Name))
            {
                Tickets.Remove(key);
                if (!mp.WorldResetManager.IsTeammateDead(peer.Name) || stage == BossReadyStage.Entrance)
                    all = false;
                continue;
            }
            if (!Tickets.TryGetValue(key, out var ticket))
            {
                var packet = new BossReadyPacket { Room = Room, Boss = id, Guest = peer.Name,
                    Stage = stage, Attempt = ++_serial, Kind = BossReadyKind.Request };
                Tickets.Add(key, ticket = new Ticket { Packet = packet });
                Log("waiting", packet);
            }
            if (ticket.Confirmed) continue;
            all = false;
            Retry(ticket, BossReadyKind.Request);
        }
        return all;
    }

    private static void Retry(Ticket ticket, BossReadyKind kind)
    {
        float now = Time.realtimeSinceStartup;
        if (now < ticket.NextSend) return;
        ticket.NextSend = now + 0.75f;
        ticket.Packet.Kind = kind;
        Main.Multiplayer.NetworkManager.SendBossReadiness(ticket.Packet);
    }

    internal static void UpdatePending()
    {
        var mp = Main.Multiplayer;
        if (Tickets.Count == 0 || !mp.CurrentlyInLevel ||
            mp.NetworkManager.IsArriving || Core.LevelManager.InsideChangeLevel ||
            mp.SpectatorCameraManager.IsViewingOtherRoom || Core.Logic?.Penitent == null || Core.Logic.Penitent.Dead)
            return;
        foreach (var entry in Tickets)
        {
            var ticket = entry.Value;
            var packet = ticket.Packet;
            if (ticket.Confirmed || packet.Room != Room) continue;
            // Keep both directions alive after a one-shot native callback.
            if (Controls(packet.Boss))
            {
                if (packet.Guest != mp.PlayerName) Retry(ticket, BossReadyKind.Request);
            }
            else if (packet.Guest == mp.PlayerName &&
                (packet.Stage == BossReadyStage.Entrance || Reached.Contains(entry.Key)))
                Retry(ticket, BossReadyKind.Ready);
        }
    }

    internal static void Receive(BossReadyPacket packet)
    {
        var mp = Main.Multiplayer;
        if (packet == null || packet.Room != Room || !mp.NetworkManager.IsConnected) return;
        string key = Key(packet.Boss, packet.Stage, packet.Guest);
        Tickets.TryGetValue(key, out var ticket);
        if (Controls(packet.Boss))
        {
            if (packet.Kind != BossReadyKind.Ready || ticket == null || ticket.Packet.Attempt != packet.Attempt)
                return;
            var peer = mp.OtherPlayerManager.FindConnectedPlayer(packet.Guest);
            if (peer == null || peer.Team != mp.PlayerTeam || peer.CurrentScene != Room || peer.IsWatchingOtherRoom ||
                mp.WorldResetManager.IsTeammateDead(peer.Name)) return;
            if (!ticket.Confirmed) Log("accepted", packet);
            ticket.Confirmed = true;
            packet.Kind = BossReadyKind.Confirmed;
            mp.NetworkManager.SendBossReadiness(packet);
            return;
        }
        if (packet.Guest != mp.PlayerName) return;
        if (packet.Kind == BossReadyKind.Request &&
            (ticket == null || packet.Attempt > ticket.Packet.Attempt))
        {
            Tickets[key] = new Ticket { Packet = packet };
            Log("requested", packet);
        }
        else if (packet.Kind == BossReadyKind.Confirmed && ticket != null && ticket.Packet.Attempt == packet.Attempt)
        {
            if (!ticket.Confirmed) Log("confirmed", packet);
            ticket.Confirmed = true;
        }
    }

    private static void Log(string state, BossReadyPacket p) =>
        ModLog.Info($"[CoopReady] {state} room={p.Room} boss={p.Boss} stage={p.Stage} guest={p.Guest} attempt={p.Attempt}");
}
