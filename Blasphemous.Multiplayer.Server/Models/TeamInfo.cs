using System;
using System.Collections.Generic;
using Blasphemous.Multiplayer.Common;

namespace Blasphemous.Multiplayer.Server.Models;

public class TeamInfo
{
    public const int NUMBER_OF_PROGRESS_TYPES = 14;

    private readonly Dictionary<string, byte>[] progressSets;
    internal readonly Dictionary<string, HashSet<string>> BrokenByScene = new();
    internal readonly Dictionary<string, string> BreakableReservations = new();
    internal readonly Dictionary<byte, byte> ElevatorStates = new();
    internal readonly Dictionary<string, Dictionary<string, Dictionary<long, byte>>> MapMarks = new();
    internal readonly Dictionary<byte, string> ElevatorTravels = new();
    internal ElevatorCall ShaftCall;
    internal readonly Server.RooftopElevator Rooftop = new();
    internal byte? SettledShaftDestination;
    internal int BreakableEpoch;
    internal readonly Dictionary<string, EnemyRoom> EnemyRooms = new();
    internal bool EnemySyncEnabled = true;

    internal sealed class EnemyRoom
    {
        internal string Executor;
        internal bool UsesHostBossChoreography;
        internal int Version;
        internal bool ResetOnRespawn;
        internal byte EncounterPhase;
        internal string EncounterWait;
        internal byte ConfessorWaveSide;
        internal readonly Dictionary<string, byte> WorldEvents = new();
        internal readonly Dictionary<string, string> Life = new();
        internal readonly Dictionary<string, string> Motion = new();
        internal readonly Dictionary<string, string> Effects = new();
        internal readonly Dictionary<string, ProjectilePacket> Shots = new();
    }

    internal void ReleaseBreakableReservations(string playerIp)
    {
        List<string> released = new();
        foreach (var pair in BreakableReservations)
        {
            if (pair.Value == playerIp)
                released.Add(pair.Key);
        }
        foreach (string key in released)
            BreakableReservations.Remove(key);
    }

    internal void ReleaseElevatorTravels(string playerIp)
    {
        if (ShaftCall?.Caller == playerIp)
            ClearElevatorCall();
        var released = new List<byte>();
        foreach (var travel in ElevatorTravels)
            if (travel.Value == playerIp)
                released.Add(travel.Key);
        foreach (byte index in released)
            ElevatorTravels.Remove(index);
    }

    internal void ClearElevatorCall()
    {
        ElevatorTravels.Remove(ShaftCall.Destination);
        ElevatorTravels.Remove(ElevatorState.PairedCabin(ShaftCall.Destination));
        ShaftCall = null;
    }

    internal sealed class ElevatorCall
    {
        internal Guid Id;
        internal string Caller;
        internal byte Destination;
        internal readonly HashSet<string> WaitingFor = new();
        internal bool SourceReady;
    }

    public TeamInfo()
    {
        // Create empty game data
        progressSets = new Dictionary<string, byte>[NUMBER_OF_PROGRESS_TYPES];
        for (int i = 0; i < NUMBER_OF_PROGRESS_TYPES; i++)
        {
            progressSets[i] = new Dictionary<string, byte>();
        }
    }

    // Adds the player progress to the server data and determines whether to send it to the rest of the players or not
    public bool AddTeamProgress(string progressId, byte progressType, byte progressValue)
    {
        Dictionary<string, byte> currentProgressSet = progressSets[progressType];

        if (!currentProgressSet.ContainsKey(progressId))
        {
            // This is a new progress
            currentProgressSet.Add(progressId, progressValue);
            return true;
        }

        byte currentValue = currentProgressSet[progressId];
        if (progressValue > currentValue)
        {
            // The new progress has a higher value than the server
            currentProgressSet[progressId] = progressValue;
            return true;
        }

        // The new progress was less than the server
        return false;
    }

    // Used by the server to send all of the server data on player connection
    public Dictionary<string, byte> GetTeamProgressSet(int progressType)
    {
        if (progressType >= 0 && progressType < progressSets.Length)
        {
            return progressSets[progressType];
        }
        
        throw new System.ArgumentOutOfRangeException("Tried to get an invalid team progress set: " + progressType);
    }

    public byte GetTeamProgressValue(int progressType, string progressId)
    {
        Dictionary<string, byte> currentProgressSet = GetTeamProgressSet(progressType);

        if (currentProgressSet.TryGetValue(progressId, out byte value))
        {
            return value;
        }
        else
        {
            return 0;
        }
    }
}
