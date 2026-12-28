using System;
using Blasphemous.Multiplayer.Common;
using Blasphemous.Multiplayer.Common.Enums;
using Blasphemous.Multiplayer.Server.Models;

namespace Blasphemous.Multiplayer.Server;

public partial class Server
{
    private const int RooftopPilotTimeout = 12000;

    internal sealed class RooftopElevator
    {
        internal int Revision, Trip, LastPilotUpdate;
        internal byte Floor, Destination, Cabin, Unlocks;
        internal string Pilot;
        internal float Progress;
    }

    private void ReceiveUniversalWorldState(string playerIp, byte[] data)
    {
        if (data.Length < 2 || data[0] != UniversalWorldSync.Rooftop ||
            !connectedPlayers.TryGetValue(playerIp, out var player))
            return;

        byte cabin = UniversalWorldSync.RooftopCabin(player.sceneName);
        if (cabin == ElevatorState.Unknown)
            return;

        var state = Core.getTeamData(player.team).Rooftop;
        switch (data[1])
        {
            case UniversalWorldSync.Ready when data.Length == 3 && UniversalWorldSync.IsFloor(data[2]):
                if (state.Revision == 0 && !player.isWatchingOtherRoom)
                {
                    state.Floor = player == sessionHost || UniversalWorldSync.IsUnlocked(data[2], state.Unlocks)
                        ? data[2] : (byte)0;
                    state.Destination = state.Floor;
                    state.Revision++;
                    BroadcastRooftop(player.team, state);
                }
                else if (state.Revision != 0)
                    SendRooftop(playerIp, state);
                return;
            case UniversalWorldSync.Reserve when data.Length == 4 && !player.isWatchingOtherRoom:
                byte requested = data[3];
                if (state.Revision == 0)
                    return;
                if (state.Pilot != null || !ElevatorState.IsValidState(cabin, requested) ||
                    data[2] != UniversalWorldSync.ProjectFloor(cabin, state.Floor) || data[2] == requested ||
                    !UniversalWorldSync.IsUnlocked(UniversalWorldSync.SharedFloor(cabin, requested), state.Unlocks))
                {
                    SendRooftop(playerIp, state, denied: true);
                    return;
                }
                state.Pilot = playerIp;
                state.Trip = ++state.Revision;
                state.Cabin = cabin;
                state.Destination = UniversalWorldSync.SharedFloor(cabin, requested);
                state.Progress = 0;
                state.LastPilotUpdate = Environment.TickCount;
                BroadcastRooftop(player.team, state);
                return;
        }

        if (player.isWatchingOtherRoom || state.Pilot != playerIp || state.Cabin != cabin ||
            data.Length < 6 || BitConverter.ToInt32(data, 2) != state.Trip)
            return;
        if (data[1] == UniversalWorldSync.Sample && data.Length == 10)
        {
            float progress = BitConverter.ToSingle(data, 6);
            if (!(progress >= state.Progress && progress <= 1))
                return;
            state.Progress = progress;
            state.LastPilotUpdate = Environment.TickCount;
            BroadcastRooftop(player.team, state, except: playerIp);
        }
        else if (data[1] == UniversalWorldSync.Arrive && data.Length == 6)
            SettleRooftop(player.team, state);
    }

    private void SendRooftop(string playerIp, RooftopElevator state, bool denied = false) =>
        Send(playerIp, new UniversalWorldSync.RooftopState(state.Revision, state.Trip, state.Floor,
            state.Destination, state.Cabin, state.Unlocks, state.Pilot == playerIp, denied, state.Progress).Pack(),
            NetworkType.UniversalWorldState);

    private void BroadcastRooftop(byte team, RooftopElevator state, string except = null)
    {
        foreach (var peer in connectedPlayers)
            if (peer.Key != except && peer.Value.team == team &&
                UniversalWorldSync.RooftopCabin(peer.Value.sceneName) != ElevatorState.Unknown)
                SendRooftop(peer.Key, state);
    }

    private void SettleRooftop(byte team, RooftopElevator state, string except = null)
    {
        state.Floor = state.Destination;
        state.Pilot = null;
        state.Trip = 0;
        state.Progress = 0;
        state.Revision++;
        BroadcastRooftop(team, state, except);
    }

    private void ReleaseRooftop(byte team, string playerIp)
    {
        var state = Core.getTeamData(team).Rooftop;
        if (state.Pilot == playerIp)
            SettleRooftop(team, state, playerIp);
    }

    private void UpdateRooftopUnlock(byte team, string flag)
    {
        var state = Core.getTeamData(team).Rooftop;
        byte next = (byte)(state.Unlocks | UniversalWorldSync.UnlockMask(flag));
        if (next == state.Unlocks)
            return;
        state.Unlocks = next;
        if (state.Revision == 0)
            return;
        state.Revision++;
        BroadcastRooftop(team, state);
    }

    private void CheckRooftopPilot(byte team)
    {
        var state = Core.getTeamData(team).Rooftop;
        if (state.Pilot != null && unchecked(Environment.TickCount - state.LastPilotUpdate) >= RooftopPilotTimeout)
            SettleRooftop(team, state);
    }
}
