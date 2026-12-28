using Framework.Managers;
using HarmonyLib;
using System.Collections.Generic;
using System.Reflection;
using Tools.Level.Actionables;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.ProgressSync.Helpers.PersistentObjects;

[HarmonyPatch]
internal static class PlatformVisibilitySync
{
    private static Component _applying;
    private static readonly AccessTools.FieldRef<FaithPlatform, bool> FaithShowing =
        AccessTools.FieldRefAccess<FaithPlatform, bool>("showing");
    private static readonly AccessTools.FieldRef<AshPlatform, bool> AshShowing =
        AccessTools.FieldRefAccess<AshPlatform, bool>("showing");

    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(FaithPlatform), "ShowAction");
        yield return AccessTools.Method(typeof(FaithPlatform), "HideAction");
        yield return AccessTools.Method(typeof(AshPlatform), "ShowAction");
        yield return AccessTools.Method(typeof(AshPlatform), "HideAction");
    }

    private static void Prefix(Component __instance, out bool __state) => __state = IsShowing(__instance);

    private static void Postfix(Component __instance, bool __state)
    {
        if (_applying == __instance || Main.Multiplayer?.NetworkManager?.IsConnected != true ||
            !Main.Multiplayer.CurrentlyInLevel || Core.LevelManager?.InsideChangeLevel != false)
            return;
        bool visible = IsShowing(__instance);
        string room = Core.LevelManager.currentLevel.LevelName;
        if (__state == visible || !BreakableSyncManager.IsRoomLayer(room, __instance.gameObject.scene.name))
            return;
        string kind = __instance is FaithPlatform ? "faith" : "ash";
        Main.Multiplayer.PlayerAudioSyncManager.Send(WorldMovementSync.Prefix + room + "/" + kind + "/" +
            WorldMovementSync.PlatformKey(__instance) + "/" + (visible ? "1" : "0"));
    }

    internal static void Receive(string room, string kind, string key, bool visible)
    {
        Component[] platforms = kind == "faith"
            ? Object.FindObjectsOfType<FaithPlatform>() : Object.FindObjectsOfType<AshPlatform>();
        foreach (var platform in platforms)
        {
            if (!BreakableSyncManager.IsRoomLayer(room, platform.gameObject.scene.name) ||
                WorldMovementSync.PlatformKey(platform) != key || IsShowing(platform) == visible)
                continue;
            try
            {
                _applying = platform;
                AccessTools.Method(platform.GetType(), visible ? "ShowAction" : "HideAction").Invoke(platform, null);
            }
            finally
            {
                _applying = null;
            }
            return;
        }
    }

    private static bool IsShowing(Component platform) =>
        platform is FaithPlatform faith ? FaithShowing(faith) : AshShowing((AshPlatform)platform);
}
