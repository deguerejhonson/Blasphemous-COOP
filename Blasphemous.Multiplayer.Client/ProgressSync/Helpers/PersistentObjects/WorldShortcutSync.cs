using Blasphemous.Multiplayer.Client.Data;
using Blasphemous.Multiplayer.Common;
using Framework.FrameworkCore;
using Framework.Managers;
using HarmonyLib;
using System.Collections.Generic;
using System.Reflection;
using Tools.Gameplay;
using Tools.Level.Actionables;
using Tools.Level.Interactables;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.ProgressSync.Helpers.PersistentObjects;

// Permanent shortcuts have exactly one shared transition. Timed puzzles, elevators,
// collectibles and NPCs remain under their own native or specialized controllers.
[HarmonyPatch]
internal static class WorldShortcutSync
{
    private static bool Handles(PersistentObject item) =>
        item is Gate or ActionableLadder or BreakableWall or TriggerReceiver or Lever or Door;

    internal static bool MatchesRoom(PersistentObject item, string room) =>
        !Handles(item) || BreakableSyncManager.IsRoomLayer(room, item.gameObject.scene.name);

    private static string Key(PersistentObject item)
    {
        if (!Handles(item))
            return null;
        var mp = Main.Multiplayer;
        string room = Core.LevelManager?.currentLevel?.LevelName;
        if (string.IsNullOrEmpty(room) || mp?.NetworkManager?.IsConnected != true ||
            !mp.config.syncSettings.worldState || !BreakableSyncManager.IsRoomLayer(room, item.gameObject.scene.name))
            return null;
        string id = item.GetPersistenID();
        if (string.IsNullOrEmpty(id) || ElevatorState.Find(room, id) != ElevatorState.Unknown)
            return null;
        int index = PersistentStates.getObjectSceneIndex(room, id);
        return index < 0 || PersistentStates.isIndividualPickup(room, index) ? null : room + "~" + index;
    }

    internal static bool IsMapped(PersistentObject item) => Key(item) != null;

    // Older saves may contain the lever but not its ladder. Recover only the
    // permanent open state of direct targets. Never replay a switch or a trip.
    internal static void RestoreLeverTargets(Lever lever, GameObject[] targets)
    {
        var progress = Main.Multiplayer.ProgressManager;
        if (targets == null || Key(lever) is not string parent || !progress.IsObjectInteracted(parent))
            return;
        foreach (var target in targets)
        {
            if (target == null)
                continue;
            var item = (PersistentObject)target.GetComponent<ActionableLadder>() ?? target.GetComponent<Gate>();
            if (item == null || Key(item) is not string key)
                continue;
            progress.AddInteractedObject(key);
            if (!item.IsOpenOrActivated() && item.gameObject.activeInHierarchy)
                ProgressManager.RestorePersistentObject(item);
        }
    }

    // Use() toggles ladders and gates. An earlier state packet or a simultaneous
    // interaction may have opened the same target before the parent event arrives.
    internal static bool SkipRepeatedOpen(PersistentObject item) =>
        Main.Multiplayer?.ProgressManager?.CurrentlyUpdatingProgress == true &&
        item.IsOpenOrActivated() && IsMapped(item);

    private static IEnumerable<MethodBase> TargetMethods()
    {
        foreach (var type in new[] { typeof(Gate), typeof(ActionableLadder), typeof(BreakableWall),
                     typeof(TriggerReceiver), typeof(Lever), typeof(Door) })
            yield return AccessTools.DeclaredMethod(type, nameof(PersistentObject.SetCurrentPersistentState));
    }

    // A mod snapshot uses a null payload. A later game load may supply a stale
    // payload for the same shortcut. Build fresh native data in either case
    // without mutating the personal save or replaying a hit, sound or interaction.
    private static bool Prefix(PersistentObject __instance, ref PersistentManager.PersistentData __0)
    {
        if (__0 != null)
        {
            var key = Key(__instance);
            if (key == null || !Main.Multiplayer.ProgressManager.IsObjectInteracted(key))
                return true;
        }
        else if (!ReferenceEquals(ProgressManager.RestoringObject, __instance))
            return true;
        else if (WorldMovementSync.UsesCabinSync(__instance, __instance.GetPersistenID()))
            return false;

        var state = __instance.GetCurrentPersistentState(string.Empty, false);
        if (state == null)
            return __0 != null;
        switch (__instance)
        {
            case Gate _:
            case ActionableLadder _:
                if (state is not BasicPersistence basic) return __0 != null;
                basic.triggered = true;
                break;
            case BreakableWall wall:
                if (!Set(state, "Life", 0f)) return __0 != null;
                RestoreBridges(wall);
                break;
            case Lever _:
                if (!Set(state, "AlreadyUsed", true)) return __0 != null;
                break;
            case TriggerReceiver _:
                if (!Set(state, "used", true)) return __0 != null;
                break;
            case Door _:
                if (!Set(state, "objectUsed", true) || !Set(state, "closed", false)) return __0 != null;
                break;
        }
        __0 = state;
        return true;
    }

    // The game keeps these concrete persistence records private.
    private static bool Set(PersistentManager.PersistentData state, string name, object value)
    {
        var field = AccessTools.DeclaredField(state.GetType(), name);
        if (field == null || field.FieldType != value.GetType())
            return false;
        field.SetValue(state, value);
        return true;
    }

    private static void RestoreBridges(BreakableWall wall)
    {
        if (wall.OnDestroy == null)
            return;
        foreach (var target in wall.OnDestroy)
        {
            var bridge = target != null ? target.GetComponent<DestroyableBridge>() : null;
            if (bridge == null || bridge.childBridge == null || bridge.Destination == null)
                continue;
            var state = bridge.GetCurrentPersistentState(string.Empty, false);
            if (state == null || !Set(state, "used", true))
                continue;
            bridge.SetCurrentPersistentState(state, false, null);
            // The live coroutine enables this collider, but the native loader only places the bridge.
            var collider = bridge.childBridge.GetComponentInChildren<Collider2D>();
            if (collider != null)
                collider.enabled = true;
        }
    }
}
