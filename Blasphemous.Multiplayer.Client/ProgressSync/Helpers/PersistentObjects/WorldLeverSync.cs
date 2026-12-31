using System;
using Blasphemous.ModdingAPI;
using HarmonyLib;
using Framework.Managers;
using Tools.Level.Interactables;
using Tools.Level.Actionables;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.ProgressSync.Helpers.PersistentObjects;

[HarmonyPatch]
internal static class WorldLeverSync
{
    internal const string Prefix = "coop/world-lever/";
    internal const byte LinkedProgress = 1;
    private static readonly AccessTools.FieldRef<Lever, GameObject[]> Targets = AccessTools.FieldRefAccess<Lever, GameObject[]>("target");
    private static readonly AccessTools.FieldRef<Lever, bool> Active = AccessTools.FieldRefAccess<Lever, bool>("active");
    private static readonly AccessTools.FieldRef<Lever, string> Activation = AccessTools.FieldRefAccess<Lever, string>("onActivation");
    private static readonly AccessTools.FieldRef<Lever, string> Deactivation = AccessTools.FieldRefAccess<Lever, string>("onDeactivation");
    private static readonly System.Reflection.MethodInfo ApplyTargets = AccessTools.DeclaredMethod(typeof(Lever), "ActivateActionable");
    private static string Room => Core.LevelManager?.currentLevel?.LevelName;
    internal static bool RecordingLinkedProgress { get; private set; }

    private static bool Enabled => !string.IsNullOrEmpty(Room) &&
        Main.Multiplayer?.NetworkManager?.IsConnected == true && Main.Multiplayer.config.syncSettings.worldState;

    private static bool IsWorldLever(Lever lever) =>
        BreakableSyncManager.IsRoomLayer(Room, lever.gameObject.scene.name) &&
        !WorldMovementSync.UsesCabinSync(lever, lever.GetPersistenID());

    private static string Key(Lever lever)
    {
        string id = lever.GetPersistenID();
        if (!string.IsNullOrEmpty(id))
            return id;
        string path = lever.gameObject.scene.name;
        for (Transform node = lever.transform; node != null; node = node.parent)
            path += "/" + node.GetSiblingIndex();
        return path;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(Lever), "SetCurrentPersistentState")]
    private static void RestoreTargets(Lever __instance, bool __runOriginal)
    {
        if (__runOriginal && __instance.Consumed && !__instance.CanBeConsumed() && Enabled &&
            IsWorldLever(__instance))
            WorldShortcutSync.RestoreLeverTargets(__instance, Targets(__instance));
    }

    private static bool CanSend(Lever lever) => Enabled && IsWorldLever(lever) &&
        !Main.Multiplayer.ProgressManager.CurrentlyUpdatingProgress;

    [HarmonyPrefix, HarmonyPatch(typeof(Lever), "ActivateActionable")]
    private static void BeforeTargets(Lever __instance, GameObject[] __0, out bool __state)
    {
        __state = RecordingLinkedProgress;
        if (CanSend(__instance))
        {
            RecordingLinkedProgress = true;
            Send(__instance, "targets");
#if COOP_DEBUG_TOOLS
            foreach (var target in __0)
                if (target != null)
                    ModLog.Info($"[CoopDiag][Lever] room={Room} lever={Key(__instance)} target={target.name}");
#endif
        }
    }

    // TriggerReceiver.Use also runs its entire target list synchronously.
    // Share the receiver once and keep the child records for late arrivals.
    [HarmonyPrefix, HarmonyPatch(typeof(TriggerReceiver), "ActivateActionable")]
    private static void BeforeReceiver(TriggerReceiver __instance, out bool __state)
    {
        __state = RecordingLinkedProgress;
        if (Enabled && !Main.Multiplayer.ProgressManager.CurrentlyUpdatingProgress &&
            WorldShortcutSync.IsMapped(__instance))
            RecordingLinkedProgress = true;
    }

    [HarmonyFinalizer, HarmonyPatch(typeof(TriggerReceiver), "ActivateActionable")]
    private static void AfterReceiver(bool __state) => RecordingLinkedProgress = __state;

    [HarmonyPrefix, HarmonyPatch(typeof(Lever), "InteractionEnd")]
    private static void BeforeEnd(Lever __instance, out bool __state)
    {
        __state = RecordingLinkedProgress;
        if (CanSend(__instance))
            RecordingLinkedProgress = true;
    }

    [HarmonyFinalizer, HarmonyPatch(typeof(Lever), "ActivateActionable")]
    private static void AfterTargets(bool __state) => RecordingLinkedProgress = __state;

    [HarmonyFinalizer, HarmonyPatch(typeof(Lever), "InteractionEnd")]
    private static void FinishEnd(bool __state) => RecordingLinkedProgress = __state;

    [HarmonyPostfix, HarmonyPatch(typeof(Lever), "InteractionEnd")]
    private static void AfterEnd(Lever __instance)
    {
        if (!CanSend(__instance))
            return;
        Send(__instance, (Active(__instance) ? "1" : "0") + (__instance.Consumed ? "1" : "0"));
        if (__instance.Consumed && !__instance.CanBeConsumed())
            Main.Multiplayer.ProgressManager.UsePersistentObject(__instance.GetPersistenID());
    }

    private static void Send(Lever lever, string action) =>
        Main.Multiplayer.NetworkManager.SendPlayerAudio(Prefix + Room + "/" + action + "/" + Key(lever));

    internal static void Receive(string message)
    {
        if (!Enabled || Core.LevelManager.InsideChangeLevel)
            return;
        string roomPrefix = Prefix + Room + "/";
        if (!message.StartsWith(roomPrefix, StringComparison.Ordinal))
            return;
        int keyStart = message.IndexOf('/', roomPrefix.Length);
        if (keyStart < 0)
            return;
        string action = message.Substring(roomPrefix.Length, keyStart - roomPrefix.Length);
        if (action is not ("targets" or "00" or "01" or "10" or "11"))
            return;

        string key = message.Substring(keyStart + 1);
        foreach (var lever in UnityEngine.Object.FindObjectsOfType<Lever>())
        {
            if (!IsWorldLever(lever) || Key(lever) != key)
                continue;
            var progress = Main.Multiplayer.ProgressManager;
            bool previous = progress.BeginRemoteAction();
            try
            {
                if (action == "targets")
                    ApplyTargets.Invoke(lever, new object[] { Targets(lever) });
                else
                {
                    Active(lever) = action[0] == '1';
                    if (action[1] == '1')
                        lever.SetLeverDownInstantly();
                    else
                        lever.SetLeverUpInstantly();
                    string nativeEvent = Active(lever) ? Activation(lever) : Deactivation(lever);
                    if (!string.IsNullOrEmpty(nativeEvent))
                        Core.Events.LaunchEvent(nativeEvent, string.Empty);
                }
            }
            catch (Exception error)
            {
                ModLog.Warn($"[CoopWorld] Lever {key} ({action}): {error.GetBaseException().Message}");
            }
            finally { progress.EndRemoteAction(previous); }
            return;
        }
    }
}