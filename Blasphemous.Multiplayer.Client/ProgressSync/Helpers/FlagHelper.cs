using Blasphemous.Multiplayer.Client.Data;
using Blasphemous.Multiplayer.Client.ProgressSync.Helpers.PersistentObjects;
using Blasphemous.Multiplayer.Common;
using Blasphemous.Multiplayer.Common.Enums;
using Framework.Managers;
using HarmonyLib;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Tools.Playmaker2.Condition;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.ProgressSync.Helpers
{
    public class FlagHelper : IProgressHelper
    {
        public void ApplyProgress(ProgressUpdate progress)
        {
            if (PersonalCherubSync.IsRescueFlag(progress.Id))
                return;
            if (progress.Id == Protocol.WardenDefeatedFlag && progress.Value == 0 &&
                Core.Events.GetFlag(progress.Id))
                return;

            if (progress.Value == 0 && GroundTrapSync.IsFlag(progress.Id))
                GroundTrapSync.Apply(progress.Id, animate: false);
            if (progress.Value == 0 && ConfessorStatueSync.IsDestroyedFlag(progress.Id))
                ConfessorStatueSync.ApplyDestroyedFlag(progress.Id, true);
            Core.Events.SetFlag(progress.Id, progress.Value == 0, false);
            if (progress.Value == 0)
                StoryNpcProgress.Apply(progress.Id);
        }

        public string GetProgressNotification(ProgressUpdate progress)
        {
            FlagState flag = FlagStates.getFlagState(progress.Id);
            return flag?.notification;
        }

        public void SendAllProgress()
        {
            Core.Events.GetCurrentPersistentState("intro", false);
        }
    }

    [HarmonyPatch(typeof(EventManager), "SetFlag")]
    class EventManager_Patch
    {
        public static void Prefix(EventManager __instance, string id, out bool? __state)
        {
            __state = null;
            if (Main.Multiplayer?.NetworkManager?.IsConnected != true ||
                Main.Multiplayer.ProgressManager.CurrentlyUpdatingProgress)
                return;

            string formatted = __instance.GetFormattedId(id);
            if (FlagStates.getFlagState(formatted) != null)
                __state = __instance.GetFlag(formatted);
        }

        public static void Postfix(EventManager __instance, string id, bool b, bool? __state)
        {
            if (!__state.HasValue || __state.Value == b)
                return;

            string formatted = __instance.GetFormattedId(id);
            // The player who landed the final hit already sent this flag.
            if (b && formatted == Protocol.WardenDefeatedFlag &&
                Main.Multiplayer.BossSyncManager.IsApplyingRemoteDamage)
                return;

            if (FlagStates.getFlagState(formatted) != null)
            {
                ProgressUpdate progress = new ProgressUpdate(formatted, ProgressType.Flag, (byte)(b ? 0 : 1));
                if (b && GroundTrapSync.IsFlag(formatted))
                    Main.Multiplayer.PlayerAudioSyncManager.Send(GroundTrapSync.Prefix + formatted);
                if (b && formatted == RoomPassageSync.BellCarrierFlag)
                    Main.Multiplayer.PlayerAudioSyncManager.Send(RoomPassageSync.BellCarrierEffect);
                Main.Multiplayer.NetworkManager.SendProgress(progress);
            }
        }
    }

    internal static class GroundTrapSync
    {
        internal const string Prefix = "coop/ground-trap/";
        private const string WaitingState = "Wait for player to enter trigger";
        private const string LiveState = "Destroy ground and SET FLAG";
        private const string SilentState = "Remove ground and destroy self";

        private static readonly Regex NativeFlag = new Regex(
            @"\AD[0-9]{2}B?Z[0-9]{2}S[0-9]{2}_GROUNDTRAP[0-9]+\z", RegexOptions.CultureInvariant);

        internal static bool IsFlag(string flag) => flag == "D09BZ01S01_CELL22GROUND" ||
            (flag != null && NativeFlag.IsMatch(flag));

        internal static void Apply(string flag, bool animate)
        {
            string room = Core.LevelManager?.currentLevel?.LevelName;
            var multiplayer = Main.Multiplayer;
            if (!IsFlag(flag) || string.IsNullOrEmpty(room) ||
                !flag.StartsWith(room + "_", System.StringComparison.Ordinal) ||
                !multiplayer.CurrentlyInLevel || Core.LevelManager.InsideChangeLevel)
                return;

            foreach (var trap in Object.FindObjectsOfType<PlayMakerFSM>())
            {
                var fsm = trap.Fsm;
                if (trap.FsmName != "GroundCollapses" || fsm.ActiveStateName != WaitingState ||
                    !BreakableSyncManager.IsRoomLayer(room, trap.gameObject.scene.name))
                    continue;

                bool matches = false;
                foreach (var state in fsm.States)
                {
                    if (state.Name != "Check if this ground already collapsed")
                        continue;
                    foreach (var action in state.Actions)
                        if (action is FlagExists check && check.flagName?.Value == flag)
                            matches = true;
                    break;
                }
                if (!matches)
                    continue;

                bool previous = multiplayer.ProgressManager.BeginRemoteAction();
                try
                {
                    fsm.SetState(animate ? LiveState : SilentState);
                    Core.Events.SetFlag(flag, true, false);
                }
                finally
                {
                    multiplayer.ProgressManager.EndRemoteAction(previous);
                }
                return;
            }
        }
    }

    // This also handles the miriam status section
    [HarmonyPatch(typeof(EventManager), "GetCurrentPersistentState")]
    class EventManagerIntro_Patch
    {
        public static bool Prefix(string dataPath, Dictionary<string, FlagObject> ___flags, List<string> ___MiriamClosedPortals)
        {
            // Calling this with 'intro' means it should send all set flags
            if (dataPath != "intro") return true;

            foreach (string flag in ___flags.Keys)
            {
                if (FlagStates.getFlagState(flag) != null && ___flags[flag].value)
                {
                    ProgressUpdate progress = new ProgressUpdate(flag, ProgressType.Flag, 0);
                    Main.Multiplayer.NetworkManager.SendProgress(progress);
                }
            }
            foreach (string portal in ___MiriamClosedPortals)
            {
                ProgressUpdate progress = new ProgressUpdate(portal, ProgressType.MiriamStatus, 0);
                Main.Multiplayer.NetworkManager.SendProgress(progress);
            }
            return false;
        }
    }
}
