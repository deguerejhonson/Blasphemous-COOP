using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Common;
using Framework.Managers;
using Framework.Map;
using HarmonyLib;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.Map;

[HarmonyPatch]
internal static class SessionMapMarks
{
    private sealed class SavedMark
    {
        public string Map { get; set; }
        public string Owner { get; set; }
        public int X { get; set; }
        public int Y { get; set; }
        public byte Type { get; set; }
    }

    private static readonly Dictionary<string, Dictionary<string, Dictionary<CellKey, MapData.MarkType>>> Marks = new();
    private static int? _hostSlot;
    private static bool _dirty;
    private static bool Active => Main.Multiplayer?.NetworkManager?.IsConnected == true &&
        Main.Multiplayer.SteamSessionManager?.IsInLobby == true;

    internal static void Reset()
    {
        SaveHostMarks();
        _hostSlot = null;
        _dirty = false;
        if (Marks.Count == 0)
            return;
        Marks.Clear();
        Main.Multiplayer.MapManager.QueueDiscoveryUpdate();
    }

    internal static void OpenHostSlot()
    {
        if (!Active || _hostSlot.HasValue || Main.Multiplayer.SteamSessionManager?.IsHost != true ||
            !Main.Multiplayer.CurrentlyInLevel || Core.Persistence == null)
            return;

        int slot = PersistentManager.GetAutomaticSlot();
        if (slot < 0)
            return;
        string path = SlotPath(slot);
        try
        {
            var saved = File.Exists(path) ? JsonConvert.DeserializeObject<List<SavedMark>>(File.ReadAllText(path)) : null;
            _hostSlot = slot;
            if (saved == null)
                return;
            foreach (var mark in saved)
            {
                if (mark == null || !MapMark.IsManual(mark.Type) || string.IsNullOrEmpty(mark.Map) ||
                    string.IsNullOrEmpty(mark.Owner))
                    continue;
                Receive(mark.Map, mark.Owner, new CellKey(mark.X, mark.Y), mark.Type, persist: false);
                Main.Multiplayer.NetworkManager.RestoreMapMark(mark.Map, mark.Owner, mark.X, mark.Y, mark.Type);
            }
        }
        catch (Exception exception)
        {
            _hostSlot = null;
            ModLog.Warn($"Could not restore the host's co-op map marks: {exception.Message}");
        }
    }

    private static string SlotPath(int slot) =>
        Path.Combine(Application.persistentDataPath, $"BlasphemousCoop-MapMarks-Slot{slot}.json");

    private static void SaveHostMarks()
    {
        if (!_hostSlot.HasValue || !_dirty)
            return;

        string path = SlotPath(_hostSlot.Value);
        string staged = path + ".tmp";
        try
        {
            var saved = new List<SavedMark>();
            foreach (var map in Marks)
                foreach (var owner in map.Value)
                    foreach (var mark in owner.Value)
                        saved.Add(new SavedMark
                        {
                            Map = map.Key, Owner = owner.Key, Type = (byte)mark.Value,
                            X = mark.Key.X, Y = mark.Key.Y
                        });
            File.WriteAllText(staged, JsonConvert.SerializeObject(saved));
            if (File.Exists(path))
                File.Replace(staged, path, path + ".bak");
            else
                File.Move(staged, path);
            _dirty = false;
        }
        catch (Exception exception)
        {
            ModLog.Warn($"Could not save the host's co-op map marks: {exception.Message}");
        }
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(PersistentManager), "DeleteSaveGame", new[] { typeof(int) })]
    private static void DeleteHostMarks(int __0, bool __result)
    {
        if (!__result)
            return;
        try
        {
            string path = SlotPath(__0);
            File.Delete(path);
            File.Delete(path + ".tmp");
            File.Delete(path + ".bak");
            if (_hostSlot == __0)
            {
                _hostSlot = null;
                Reset();
            }
        }
        catch (Exception exception)
        {
            ModLog.Warn($"Could not delete co-op marks for slot {__0}: {exception.Message}");
        }
    }

    internal static void Receive(string map, string owner, CellKey cell, byte type, bool persist = true)
    {
        if (!Active || string.IsNullOrEmpty(map) || string.IsNullOrEmpty(owner) ||
            (type != MapMark.Removed && !MapMark.IsManual(type)))
            return;
        if (!Marks.TryGetValue(map, out var owners))
        {
            if (type == MapMark.Removed)
                return;
            owners = new Dictionary<string, Dictionary<CellKey, MapData.MarkType>>();
            Marks.Add(map, owners);
        }
        if (!owners.TryGetValue(owner, out var owned))
        {
            if (type == MapMark.Removed)
                return;
            owned = new Dictionary<CellKey, MapData.MarkType>();
            owners.Add(owner, owned);
        }
        if (type == MapMark.Removed)
        {
            if (!owned.Remove(cell))
                return;
        }
        else
        {
            if (owned.TryGetValue(cell, out var previous) && previous == (MapData.MarkType)type)
                return;
            owned[cell] = (MapData.MarkType)type;
        }
        if (persist && _hostSlot.HasValue)
        {
            _dirty = true;
            SaveHostMarks();
        }
        Main.Multiplayer.MapManager.QueueDiscoveryUpdate();
    }

    private static bool Owns(CellKey key, MapData map) => key != null && !string.IsNullOrEmpty(map?.Name) &&
        Marks.TryGetValue(map.Name, out var owners) &&
        owners.TryGetValue(Main.Multiplayer.PlayerName, out var owned) && owned.ContainsKey(key);

    [HarmonyPrefix]
    [HarmonyPatch(typeof(NewMapManager), nameof(NewMapManager.CanAddMark))]
    private static bool CanAdd(CellKey __0, MapData ___CurrentMap, ref bool __result)
    {
        if (!Active)
            return true;
        __result = CanPlace(__0, ___CurrentMap);
        return false;
    }

    private static bool CanPlace(CellKey key, MapData map) =>
        key != null && map?.CellsByCellKey != null && map.CellsByCellKey.TryGetValue(key, out var cell) &&
        !string.IsNullOrEmpty(map.Name) && cell.Revealed && (int)cell.Type == 0 && !Owns(key, map);

    [HarmonyPrefix]
    [HarmonyPatch(typeof(NewMapManager), nameof(NewMapManager.IsMarkOnCell))]
    private static bool IsMarked(CellKey __0, MapData ___CurrentMap, ref bool __result)
    {
        if (!Active)
            return true;
        __result = Owns(__0, ___CurrentMap);
        return false;
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(NewMapManager), nameof(NewMapManager.AddMarkOnCell))]
    private static bool Add(CellKey __0, MapData.MarkType __1, MapData ___CurrentMap, ref bool __result)
    {
        if (!Active || !MapMark.IsManual((byte)__1))
            return true;
        __result = CanPlace(__0, ___CurrentMap);
        if (__result)
            Publish(___CurrentMap.Name, __0, (byte)__1);
        return false;
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(NewMapManager), nameof(NewMapManager.RemoveMarkOnCell))]
    private static bool Remove(CellKey __0, MapData ___CurrentMap, ref bool __result)
    {
        if (!Active)
            return true;
        __result = Owns(__0, ___CurrentMap);
        if (__result)
            Publish(___CurrentMap.Name, __0, MapMark.Removed);
        return false;
    }

    private static void Publish(string map, CellKey key, byte type)
    {
        Receive(map, Main.Multiplayer.PlayerName, key, type);
        Main.Multiplayer.NetworkManager.SendMapMark(map, key.X, key.Y, type);
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(NewMapManager), nameof(NewMapManager.GetAllMarks))]
    private static void MergeVisibleMarks(MapData ___CurrentMap,
        Dictionary<CellKey, List<MapData.MarkType>> __result)
    {
        if (!Active || __result == null || ___CurrentMap?.CellsByCellKey == null ||
            string.IsNullOrEmpty(___CurrentMap.Name) || !Marks.TryGetValue(___CurrentMap.Name, out var owners))
            return;

        foreach (var owned in owners.Values)
            foreach (var mark in owned)
            {
                if (!___CurrentMap.CellsByCellKey.TryGetValue(mark.Key, out var cell) || !cell.Revealed)
                    continue;
                if (!__result.TryGetValue(mark.Key, out var types))
                {
                    types = new List<MapData.MarkType>();
                    __result.Add(mark.Key, types);
                }
                types.Add(mark.Value);
            }
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(MapRenderer), nameof(MapRenderer.UpdateMarks))]
    private static void BeforeDrawMarks(RectTransform ___markRoot, out int __state)
    {
        __state = Active && Marks.Count > 0 && ___markRoot != null ? ___markRoot.childCount : -1;
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(MapRenderer), nameof(MapRenderer.UpdateMarks))]
    private static void ArrangeMarks(RectTransform ___markRoot, int __state)
    {
        if (__state < 0 || ___markRoot == null)
            return;

        var groups = new Dictionary<Vector3, List<RectTransform>>();
        // Old marker objects are still children until Unity finishes this frame.
        for (int index = __state; index < ___markRoot.childCount; index++)
        {
            if (!(___markRoot.GetChild(index) is RectTransform icon))
                continue;
            if (!groups.TryGetValue(icon.localPosition, out var group))
            {
                group = new List<RectTransform>();
                groups.Add(icon.localPosition, group);
            }
            group.Add(icon);
        }

        foreach (var entry in groups)
        {
            var group = entry.Value;
            if (group.Count < 2)
                continue;
            int columns = Mathf.CeilToInt(Mathf.Sqrt(group.Count));
            int rows = Mathf.CeilToInt((float)group.Count / columns);
            float width = group[0].rect.width / columns;
            float height = group[0].rect.height / columns;
            for (int index = 0; index < group.Count; index++)
            {
                var icon = group[index];
                icon.localScale = Vector3.one / columns;
                icon.localPosition = entry.Key + new Vector3(
                    (index % columns - (columns - 1) * 0.5f) * width,
                    ((rows - 1) * 0.5f - index / columns) * height, 0f);
            }
        }
    }
}
