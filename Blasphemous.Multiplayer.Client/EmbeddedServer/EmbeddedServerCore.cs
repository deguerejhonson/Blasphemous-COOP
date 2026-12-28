using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Server.Models;
using System.Collections.Generic;

namespace Blasphemous.Multiplayer.Server
{
    internal static class Core
    {
        private static readonly Dictionary<byte, TeamInfo> teamGameDatas = new();

        public static TeamInfo getTeamData(byte team)
        {
            if (!teamGameDatas.TryGetValue(team, out TeamInfo data))
            {
                data = new TeamInfo();
                teamGameDatas.Add(team, data);
            }
            return data;
        }

        public static void removeUnusedGameData(Dictionary<string, PlayerInfo> allPlayers)
        {
            List<byte> unused = new();
            foreach (byte team in teamGameDatas.Keys)
            {
                bool inUse = false;
                foreach (PlayerInfo player in allPlayers.Values)
                {
                    if (player.team == team)
                    {
                        inUse = true;
                        break;
                    }
                }
                if (!inUse) unused.Add(team);
            }
            foreach (byte team in unused) teamGameDatas.Remove(team);
        }

        public static void Reset() => teamGameDatas.Clear();
    }

    internal static class Logger
    {
        public static void Info(object message) => ModLog.Info("[Room server] " + message);
        public static void Warn(object message) => ModLog.Warn("[Room server] " + message);
        public static void Error(object message) => ModLog.Error("[Room server] " + message);
        public static void ProgressGood(object message) => ModLog.Info("[Room server] " + message);
        public static void ProgressBad(object message) => ModLog.Warn("[Room server] " + message);
    }
}
