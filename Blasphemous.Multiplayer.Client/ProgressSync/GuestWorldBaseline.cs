using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Common;
using Framework.FrameworkCore;
using Framework.Managers;
using Framework.Map;
using FullSerializer;
using Gameplay.GameControllers.Environment.Breakable;
using Gameplay.UI;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using UnityEngine;
using Achievement = Framework.Achievements.Achievement;
using NativeSnapshot = Framework.Managers.PersistentManager.SnapShot;
using InventoryData = Framework.Managers.InventoryManager.InventoryPersistenceData;
using NativeData = Framework.Managers.PersistentManager.PersistentData;

namespace Blasphemous.Multiplayer.Client.ProgressSync;

[HarmonyPatch]
internal static class GuestWorldBaseline
{
    private sealed class MapView
    {
        public long[] Cells { get; set; }
        public string[] Secrets { get; set; }
        public Dictionary<long, byte> Marks { get; set; }
    }

    private sealed class WorldPayload
    {
        public string NativeWorld { get; set; }
        public int? HostSlot { get; set; }
        public Dictionary<string, MapView> Maps { get; set; }
        public string[] QuestItems { get; set; }
        public int[] BrokenObjects { get; set; }
        public string[] InteractedObjects { get; set; }
    }

    private static readonly AccessTools.FieldRef<LevelManager, Dictionary<string, Level>> Levels =
        AccessTools.FieldRefAccess<LevelManager, Dictionary<string, Level>>("levels");
    private static readonly AccessTools.FieldRef<PersistentManager, NativeSnapshot> CurrentSnapshot =
        AccessTools.FieldRefAccess<PersistentManager, NativeSnapshot>("currentSnapshot");
    private static readonly AccessTools.FieldRef<PersistentManager, bool> IsLoadingSlot =
        AccessTools.FieldRefAccess<PersistentManager, bool>("InsideLoadProcess");
    private static readonly AccessTools.FieldRef<PersistentManager, bool> IsSavingSlot =
        AccessTools.FieldRefAccess<PersistentManager, bool>("InsideSaveProcess");
    private static readonly AccessTools.FieldRef<PersistentManager, bool> IsLoadingRoom =
        AccessTools.FieldRefAccess<PersistentManager, bool>("InsideLoadLevelProcess");
    private static readonly AccessTools.FieldRef<NewMapManager, Dictionary<string, MapData>> Maps =
        AccessTools.FieldRefAccess<NewMapManager, Dictionary<string, MapData>>("Maps");
    private static readonly AccessTools.FieldRef<BreakableManager, List<int>> Breakables =
        AccessTools.FieldRefAccess<BreakableManager, List<int>>("breakablesId");
    private static readonly MethodInfo SaveSnapshot = AccessTools.DeclaredMethod(typeof(PersistentManager), "SaveSnapShot");
    private static readonly MethodInfo LoadSnapshot = AccessTools.DeclaredMethod(typeof(PersistentManager), "LoadSnapShot");
    private static readonly MethodInfo WriteSlot = AccessTools.DeclaredMethod(typeof(PersistentManager), "SaveGame_Internal");

    private const int MaxExpandedBytes = 16 * 1024 * 1024;
    private const string ArrivalBlocker = "COOP_WORLD_ARRIVAL";
    private static WorldPayload _pending;
    private static NativeSnapshot _pendingNative, _personalNative;
    private static int _personalSlot;
    private static string _personalRoom, _returnRoom;
    private static Vector2? _personalPosition, _returnPosition;
    private static int[] _personalBreakables;
    private static string[] _personalCherubFlags;
    private static List<string> _personalInteracted;
    private static HashSet<int> _sessionBreakables;
    private static bool _captureOnly, _writingPersonal, _skipOutgoingRoom, _returnLoading, _sessionInstalled;
    private static bool _loadingSelectedSlot, _checkingPersonalCompletion;

    internal static bool Ready => _personalNative != null;
    internal static bool HasPendingWorld => _pendingNative != null;
    internal static bool IsReturning => _returnRoom != null;

    private static bool ReplayingBorrowedSave =>
        _captureOnly || (_skipOutgoingRoom && !_loadingSelectedSlot) || IsReturning ||
        (Ready && (IsLoadingRoom(Core.Persistence) || IsLoadingSlot(Core.Persistence) ||
            Main.Multiplayer.NetworkManager.IsArriving));

    private static bool ReplayingAchievementInputs =>
        !_checkingPersonalCompletion &&
        (ReplayingBorrowedSave || Main.Multiplayer?.SpectatorCameraManager?.IsViewingOtherRoom == true ||
         Main.Multiplayer?.SpectatorCameraManager?.IsChangingView == true ||
         (Ready && Main.Multiplayer?.ProgressManager?.ApplyingReceivedProgress == true));

    [HarmonyPostfix]
    [HarmonyPatch(typeof(GameModeManager), "ShouldProgressAchievements")]
    private static void IsolateAchievementProgress(ref bool __result) =>
        __result &= !ReplayingAchievementInputs;

    [HarmonyPrefix]
    [HarmonyPatch(typeof(AchievementsManager), nameof(AchievementsManager.GrantAchievement))]
    private static bool IsolateManagedAchievementGrant(string __0) => AllowAchievementGrant(__0);

    [HarmonyPrefix]
    [HarmonyPatch(typeof(Achievement), nameof(Achievement.Grant))]
    private static bool IsolateDirectAchievementGrant(Achievement __instance) =>
        __instance.IsGranted() || AllowAchievementGrant(__instance.Id);

    private static bool AllowAchievementGrant(string id)
    {
        if (!ReplayingAchievementInputs)
            return true;

        ModLog.Info($"[CoopAchievement] Ignored replayed grant for {id}");
        return false;
    }

    // AC46 reads completion from the active map, world flags, inventory and stats.
    [HarmonyPrefix]
    [HarmonyPatch(typeof(AchievementsManager), nameof(AchievementsManager.CheckProgressToAC46))]
    private static bool CheckPersonalCompletionOnly() => !Ready || _checkingPersonalCompletion;

    [HarmonyPrefix]
    [HarmonyPatch(typeof(AchievementsManager), "SetAchievementProgress")]
    private static bool IsolateAchievementSubmission(string __0, float __1)
    {
        if (!ReplayingAchievementInputs)
        {
            var network = Main.Multiplayer?.NetworkManager;
            if (__1 >= 100f && (network?.IsConnected == true || _checkingPersonalCompletion))
            {
                string role = _checkingPersonalCompletion ? "return" : Ready ? "guest" : "host";
                ModLog.Info($"[CoopAchievement] Native unlock submitted: {__0}, role={role}, room={Core.LevelManager?.currentLevel?.LevelName}");
            }
            return true;
        }

        ModLog.Info($"[CoopAchievement] Ignored achievement submission during save or progress replay: {__0}");
        return false;
    }

    internal static byte[] CaptureNetwork()
    {
        if (!CanCapture())
            return null;

        var native = CaptureCurrent();
        var shared = new NativeSnapshot();
        foreach (var room in native.sceneElements)
            shared.sceneElements.Add(room.Key, room.Value);
        foreach (string id in WorldManagers())
            if (native.commonElements.TryGetValue(id, out var data))
                shared.commonElements.Add(id, data);

        if (!shared.commonElements.ContainsKey(Core.Events.GetPersistenID()))
            throw new InvalidOperationException("The captured world is missing native event state.");
        var serialization = new fsSerializer().TrySerialize(shared, out fsData encoded);
        if (serialization.Failed)
            throw new InvalidOperationException($"Could not serialize the host's world: {serialization.FormattedMessages}");

        var payload = new WorldPayload
        {
            NativeWorld = fsJsonPrinter.CompressedJson(encoded),
            HostSlot = PersistentManager.GetAutomaticSlot(),
            Maps = CaptureMaps(),
            QuestItems = ReadInventory()?.ownQuestItems?.ToArray() ?? new string[0],
            BrokenObjects = CaptureBrokenObjects(),
            InteractedObjects = Main.Multiplayer.ProgressManager.SaveInteractedObjects().ToArray()
        };
        byte[] raw = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(payload));
        if (raw.Length > MaxExpandedBytes)
            return null;

        using var output = new MemoryStream();
        using (var zip = new GZipStream(output, CompressionMode.Compress, true))
            zip.Write(raw, 0, raw.Length);
        return output.Length <= Protocol.MaxWorldBaselineBytes ? output.ToArray() : null;
    }

    private static IEnumerable<string> WorldManagers()
    {
        if (Core.Events != null) yield return Core.Events.GetPersistenID();
        if (Core.GameModeManager != null) yield return Core.GameModeManager.GetPersistenID();
        if (Core.SpawnManager != null) yield return Core.SpawnManager.GetPersistenID();
        if (Core.Alms != null) yield return Core.Alms.GetPersistenID();
    }

    internal static bool StageNetwork(byte[] message)
    {
        if (Ready || HasPendingWorld || Core.Events == null || message == null ||
            message.Length == 0 || message.Length > Protocol.MaxWorldBaselineBytes)
            return false;
        try
        {
            using var compressed = new MemoryStream(message);
            using var zip = new GZipStream(compressed, CompressionMode.Decompress);
            using var expanded = new MemoryStream();
            var block = new byte[8192];
            int count;
            while ((count = zip.Read(block, 0, block.Length)) > 0)
            {
                if (expanded.Length + count > MaxExpandedBytes)
                    return false;
                expanded.Write(block, 0, count);
            }

            var payload = JsonConvert.DeserializeObject<WorldPayload>(Encoding.UTF8.GetString(expanded.ToArray()),
                new JsonSerializerSettings { MaxDepth = 48, MetadataPropertyHandling = MetadataPropertyHandling.Ignore });
            if (payload?.Maps == null || payload.QuestItems == null || payload.BrokenObjects == null ||
                payload.InteractedObjects == null || !TryReadNativeWorld(payload.NativeWorld, out var native))
                return false;
            _pending = payload;
            _pendingNative = native;
            return true;
        }
        catch (Exception exception)
        {
            ModLog.Warn($"[CoopSave] Rejected host world: {exception.Message}");
            return false;
        }
    }

    private static bool TryReadNativeWorld(string json, out NativeSnapshot snapshot)
    {
        snapshot = null;
        if (string.IsNullOrEmpty(json))
            return false;

        // FullSerializer uses type metadata for native PersistentData subclasses.
        using (var reader = new JsonTextReader(new StringReader(json)) { MaxDepth = 48 })
        {
            var tree = JObject.Load(reader, new JsonLoadSettings
            {
                DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error
            });
            foreach (var property in tree.Descendants().OfType<JProperty>())
            {
                if (property.Name != "$type")
                    continue;
                if (property.Value.Type != JTokenType.String || !IsNativeStateType((string)property.Value))
                    return false;
            }
        }

        if (fsJsonParser.Parse(json, out fsData data).Failed ||
            new fsSerializer().TryDeserialize(data, ref snapshot).Failed ||
            snapshot?.commonElements == null || snapshot.sceneElements == null)
            return false;
        var permitted = new HashSet<string>(WorldManagers());
        return snapshot.commonElements.Keys.All(permitted.Contains) &&
            snapshot.commonElements.TryGetValue(Core.Events.GetPersistenID(), out var events) &&
            events is EventManager.FlagPersistenceData &&
            snapshot.sceneElements.Values.All(room => room != null);
    }

    private static bool IsNativeStateType(string qualifiedName)
    {
        var assembly = typeof(NativeData).Assembly;
        string[] parts = qualifiedName.Split(',');
        if (parts.Length > 1 && parts[1].Trim() != assembly.GetName().Name)
            return false;
        Type type = assembly.GetType(parts[0], false);
        return type != null && (type == typeof(NativeSnapshot) || typeof(NativeData).IsAssignableFrom(type));
    }

    private static bool CanCapture() =>
        Core.Persistence != null && Core.Events != null && Core.InventoryManager != null &&
        Core.NewMapManager != null && Core.Logic?.Penitent != null &&
        !IsLoadingSlot(Core.Persistence) && !IsSavingSlot(Core.Persistence) &&
        !IsLoadingRoom(Core.Persistence) && Core.LevelManager?.InsideChangeLevel == false &&
        !string.IsNullOrEmpty(Core.LevelManager.currentLevel?.LevelName) &&
        Core.LevelManager.currentLevel.LevelName != "MainMenu" && PersistentManager.GetAutomaticSlot() >= 0;

    private static NativeSnapshot CaptureCurrent()
    {
        var capture = new NativeSnapshot();
        var current = CurrentSnapshot(Core.Persistence);
        if (current != null)
        {
            foreach (var entry in current.commonElements)
                capture.commonElements.Add(entry.Key, entry.Value);
            foreach (var room in current.sceneElements)
                capture.sceneElements.Add(room.Key, new Dictionary<string, NativeData>(room.Value));
        }

        _captureOnly = true;
        try
        {
            SaveSnapshot.Invoke(Core.Persistence, new object[] { capture, Core.LevelManager.currentLevel.LevelName, true, string.Empty });
            return capture;
        }
        finally
        {
            _captureOnly = false;
        }
    }

    internal static bool InstallPendingWorld()
    {
        if (!HasPendingWorld || !CanCapture())
            return false;
        try
        {
            var personal = CaptureCurrent();
            var personalMarks = Maps(Core.NewMapManager).ToDictionary(map => map.Key, map =>
                map.Value.Marks.Where(mark => MapMark.IsManual((byte)mark.Value)).ToArray());
            var penitent = Core.Logic.Penitent;
            _personalSlot = PersistentManager.GetAutomaticSlot();
            _personalRoom = Core.LevelManager.currentLevel.LevelName;
            _personalPosition = penitent.PlatformCharacterController?.IsGrounded == true
                ? (Vector2?)penitent.transform.position : null;
            _personalBreakables = CaptureBrokenObjects();
            _personalInteracted = Main.Multiplayer.ProgressManager.SaveInteractedObjects();
            _personalNative = personal;
            _personalCherubFlags = PersonalCherubSync.CapturePersonalFlags();
            _skipOutgoingRoom = true;
            PersonalPickupSync.ClearPickupSources();
            // Native achievement snapshots reference the same mutable objects as the live manager.
            var achievements = PersonalAchievements(personal);
            if (achievements?.achievements != null)
                achievements.achievements = achievements.achievements.Select(item => new Achievement(item)).ToList();

            var inventory = ReadInventory();
            if (inventory == null || string.IsNullOrEmpty(inventory.UniqId))
                throw new InvalidOperationException("Personal inventory was unavailable.");
            inventory.ownQuestItems = new List<string>(PersonalPickupSync.PrepareGuestInventory(personal, _pendingNative,
                _pending.QuestItems, inventory.ownQuestItems ?? new List<string>()));
            _pendingNative.commonElements[inventory.UniqId] = inventory;
            PersonalPickupSync.PrepareGuestUpgrades(personal, _pendingNative);

            CurrentSnapshot(Core.Persistence) = _pendingNative;
            Main.Multiplayer.ProgressManager.LoadInteractedObjects(new List<string>(_pending.InteractedObjects));
            _sessionBreakables = new HashSet<int>(_pending.BrokenObjects);
            ApplyBrokenObjects(_pending.BrokenObjects);
            PersonalCherubSync.PrepareGuestSet(_pendingNative, _personalSlot, _pending.HostSlot);
            ApplyCommon(_pendingNative);
            PersonalCherubSync.ApplyGuestFlags();
            ApplyMaps(_pending.Maps, personalMarks);
            if (Core.GuiltManager?.GetDropsCount() > 0)
                Core.GuiltManager.ResetGuilt(false);
            Core.Input?.SetBlocker(ArrivalBlocker, true);

            ModLog.Info($"[CoopSave] Loaded host world before room activation. Slot {_personalSlot} isolated; " +
                $"rooms={_pendingNative.sceneElements.Count}, warden defeated={Core.Events.GetFlag(Protocol.WardenDefeatedFlag)}");
            _sessionInstalled = true;
            ClearPending();
            return true;
        }
        catch (Exception exception)
        {
            ModLog.Warn($"[CoopSave] Host world could not be installed: {exception}");
            RestorePersonal(reloadRoom: true);
            return false;
        }
    }

    private static void ApplyCommon(NativeSnapshot snapshot) =>
        LoadSnapshot.Invoke(Core.Persistence, new object[] { snapshot, string.Empty, true, string.Empty });

    internal static void CompleteArrival() => Core.Input?.SetBlocker(ArrivalBlocker, false);

    internal static List<string> PersonalInteractedForSave() => _personalInteracted == null
        ? null : new List<string>(_personalInteracted);

    internal static void RestorePersonal(bool reloadRoom = false)
    {
        ClearPending();
        CompleteArrival();
        var personal = _personalNative;
        if (personal == null)
            return;

        _skipOutgoingRoom = true;
        var session = CurrentSnapshot(Core.Persistence);
        CurrentSnapshot(Core.Persistence) = personal;
        Main.Multiplayer.ProgressManager.LoadInteractedObjects(_personalInteracted);
        ApplyBrokenObjects(_personalBreakables);
        try
        {
            bool personalChanged = false;
            try
            {
                if (_sessionInstalled)
                {
                    var sessionInventory = ReadInventory();
                    personalChanged = MergePersonalInventory(personal, sessionInventory) |
                        PersonalPickupSync.MergePersonalUpgrades(personal, sessionInventory) |
                        PersonalPickupSync.MergePersonalPickupSources(personal, session) |
                        CaptureEarnedAchievements(personal) |
                        CapturePersonalSwordSkills(personal);
                }
            }
            finally
            {
                try
                {
                    ApplyCommon(personal);
                }
                finally
                {
                    PersonalCherubSync.RestorePersonalFlags(_personalCherubFlags);
                }
            }
            if (personalChanged && _personalSlot == PersistentManager.GetAutomaticSlot())
            {
                if (Core.Logic?.Penitent != null && Core.AchievementsManager != null)
                {
                    _checkingPersonalCompletion = true;
                    try
                    {
                        Core.AchievementsManager.CheckProgressToAC46();
                    }
                    finally
                    {
                        _checkingPersonalCompletion = false;
                    }
                }

                _writingPersonal = true;
                try
                {
                    if (WriteSlot.Invoke(Core.Persistence, new object[] { _personalSlot }) is not true)
                        ModLog.Warn("[CoopSave] The personal slot did not accept the recovered progress");
                }
                finally
                {
                    _writingPersonal = false;
                }
            }
        }
        catch (Exception exception)
        {
            ModLog.Error($"[CoopSave] Could not restore the personal world: {exception}");
        }
        finally
        {
            _personalNative = null;
            _sessionInstalled = false;
            _personalCherubFlags = null;
            PersonalCherubSync.FinishGuestSet();
            PersonalPickupSync.ClearPickupSources();
            _personalInteracted = null;
            _personalBreakables = null;
            _sessionBreakables = null;
        }

        Main.Multiplayer.MapManager.QueueDiscoveryUpdate();
        if (reloadRoom && !string.IsNullOrEmpty(_personalRoom) && _personalRoom != "MainMenu")
        {
            _returnRoom = _personalRoom;
            _returnPosition = _personalPosition;
        }
        _personalRoom = null;
        _personalPosition = null;
    }

    private static AchievementsManager.AchievementPersistenceData PersonalAchievements(NativeSnapshot personal) =>
        Core.AchievementsManager != null &&
        personal.commonElements.TryGetValue(Core.AchievementsManager.GetPersistenID(), out var state)
            ? state as AchievementsManager.AchievementPersistenceData : null;

    private static bool CaptureEarnedAchievements(NativeSnapshot personal)
    {
        var current = Core.AchievementsManager?.GetCurrentPersistentState(string.Empty, true)
            as AchievementsManager.AchievementPersistenceData;
        var saved = PersonalAchievements(personal)?.achievements;
        if (current?.achievements == null || saved == null)
            return false;

        bool changed = false;
        foreach (var achievement in current.achievements)
        {
            int index = saved.FindIndex(item => item.Id == achievement.Id);
            if (index < 0)
            {
                if (achievement.Progress <= 0)
                    continue;
                saved.Add(new Achievement(achievement));
            }
            else
            {
                if (achievement.Progress <= saved[index].Progress)
                    continue;
                saved[index] = new Achievement(achievement);
            }
            changed = true;
        }
        return changed;
    }

    private static bool CapturePersonalSwordSkills(NativeSnapshot personal)
    {
        var manager = Core.SkillManager;
        if (manager?.GetCurrentPersistentState(string.Empty, true) is not SkillManager.SkillsPersistenceData current ||
            current.Skills == null || !personal.commonElements.TryGetValue(current.UniqId, out var data) ||
            data is not SkillManager.SkillsPersistenceData original || original.Skills == null ||
            (current.Skills.Count == original.Skills.Count && current.Skills.All(skill =>
                original.Skills.TryGetValue(skill.Key, out bool unlocked) && unlocked == skill.Value)))
            return false;
        personal.commonElements[current.UniqId] = current;
        return true;
    }

    private static InventoryData ReadInventory() =>
        Core.InventoryManager?.GetCurrentPersistentState(string.Empty, true) as InventoryData;

    private static bool MergePersonalInventory(NativeSnapshot personal, InventoryData session)
    {
        if (session == null || !personal.commonElements.TryGetValue(session.UniqId, out var state) ||
            state is not InventoryData inventory)
            return false;
        return AddOwned(inventory.ownRellics, session.ownRellics) |
            AddOwned(inventory.ownBeads, session.ownBeads) |
            AddOwned(inventory.ownPrayers, session.ownPrayers) |
            AddOwned(inventory.ownCollectibleItems, session.ownCollectibleItems) |
            AddOwned(inventory.ownSwords, session.ownSwords);
    }

    private static bool AddOwned(List<string> personal, List<string> session)
    {
        if (personal == null || session == null)
            return false;
        var known = new HashSet<string>(personal, StringComparer.OrdinalIgnoreCase);
        int count = personal.Count;
        personal.AddRange(session.Where(item => !string.IsNullOrEmpty(item) && known.Add(item)));
        return personal.Count != count;
    }

    internal static void ScheduleMenuReturn()
    {
        CancelReturn();
        _returnRoom = "MainMenu";
    }

    internal static void CancelReturn()
    {
        _returnRoom = null;
        _returnPosition = null;
        _returnLoading = false;
    }

    internal static void UpdateReturn()
    {
        if (_returnRoom == null)
            return;
        var levels = Core.LevelManager;
        if (levels?.currentLevel?.LevelName == "MainMenu")
        {
            _skipOutgoingRoom = false;
            CancelReturn();
            return;
        }
        if (levels?.InsideChangeLevel != false || Core.UI?.Fade?.IsActive == true)
            return;
        if (Core.Logic?.IsPaused != false)
        {
            if (!_returnLoading && UIController.instance?.IsShowingMenu == true)
                UIController.instance.HidePauseMenu();
            return;
        }
        if (!_returnLoading)
        {
            if (_returnRoom == "MainMenu")
            {
                _returnLoading = true;
                Core.Logic.LoadMenuScene(true);
                return;
            }

            if (Core.Logic?.Penitent == null)
                return;
            _returnLoading = true;
            levels.ChangeLevel(_returnRoom, false, true, true, null);
            return;
        }

        var penitent = Core.Logic?.Penitent;
        if (levels.currentLevel?.LevelName != _returnRoom || penitent == null || penitent.Dead ||
            penitent.PlatformCharacterController?.isActiveAndEnabled != true)
            return;
        if (_returnPosition.HasValue)
            penitent.Teleport(_returnPosition.Value);
        CancelReturn();
        ModLog.Info("[CoopSave] Personal room reloaded");
    }

    private static void ClearPending()
    {
        _pending = null;
        _pendingNative = null;
    }

    private static Dictionary<string, MapView> CaptureMaps() =>
        Maps(Core.NewMapManager).ToDictionary(map => map.Key, map => new MapView
        {
            Cells = map.Value.Cells.Where(cell => cell.Revealed)
                .Select(cell => MapMark.Cell(cell.CellKey.X, cell.CellKey.Y)).ToArray(),
            Secrets = map.Value.Secrets.Where(secret => secret.Value.Revealed).Select(secret => secret.Key).ToArray(),
            Marks = map.Value.Marks.Where(mark => !MapMark.IsManual((byte)mark.Value))
                .ToDictionary(mark => MapMark.Cell(mark.Key.X, mark.Key.Y), mark => (byte)mark.Value)
        });

    private static void ApplyMaps(Dictionary<string, MapView> views,
        Dictionary<string, KeyValuePair<CellKey, MapData.MarkType>[]> personalMarks)
    {
        foreach (var map in Maps(Core.NewMapManager))
        {
            views.TryGetValue(map.Key, out var view);
            var cells = new HashSet<long>(view?.Cells ?? new long[0]);
            var secrets = new HashSet<string>(view?.Secrets ?? new string[0]);
            foreach (var cell in map.Value.Cells)
                cell.Revealed = cells.Contains(MapMark.Cell(cell.CellKey.X, cell.CellKey.Y));
            foreach (var secret in map.Value.Secrets)
                secret.Value.Revealed = secrets.Contains(secret.Key);
            map.Value.Marks.Clear();
            if (personalMarks.TryGetValue(map.Key, out var marks))
                foreach (var mark in marks)
                    map.Value.Marks[mark.Key] = mark.Value;
            if (view?.Marks == null)
                continue;
            foreach (var mark in view.Marks)
            {
                var key = new CellKey((int)(mark.Key >> 32), (int)mark.Key);
                if (map.Value.CellsByCellKey.ContainsKey(key))
                    map.Value.Marks[key] = (MapData.MarkType)mark.Value;
            }
        }
        Main.Multiplayer.MapManager.QueueDiscoveryUpdate();
    }

    internal static bool StartedBrokenInSession(int hash) => _sessionBreakables?.Contains(hash) == true;

    internal static void ClearSessionBrokenObjects() => _sessionBreakables?.Clear();

    private static int[] CaptureBrokenObjects() => Core.Logic?.BreakableManager is BreakableManager manager
        ? Breakables(manager).ToArray() : new int[0];

    private static void ApplyBrokenObjects(int[] ids)
    {
        if (Core.Logic?.BreakableManager is BreakableManager manager)
            Breakables(manager) = new List<int>(ids);
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(LevelManager), "LoadAndActivateLevel")]
    private static void PurgePreviousWorldLayers(LevelManager __instance, ref IEnumerator __result)
    {
        if (_skipOutgoingRoom)
            __result = LoadWithFreshLayers(__instance, __result);
    }

    private static IEnumerator LoadWithFreshLayers(LevelManager manager, IEnumerator load)
    {
        // Normal deactivation unloads LOGIC but caches layout, decoration and other layers.
        foreach (var room in Levels(manager).Values.ToArray())
        {
            if (room.LevelName == "MainMenu")
                continue;
            if (room.CurrentStatus == LevelManager.LevelStatus.Loaded ||
                room.CurrentStatus == LevelManager.LevelStatus.Deactivated)
                yield return room.UnLoad();
        }
        Core.Logic?.EnemySpawner?.Reset();
        yield return load;
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(PersistentManager), "LoadSnapShot")]
    private static void PreparePersonalRoomPickups(NativeSnapshot __0, string __1)
    {
        if (__0 == null || string.IsNullOrEmpty(__1))
            return;
        if (Ready && __0 != _personalNative)
            PersonalPickupSync.RestorePersonalPickupSources(_personalNative, __0, __1);
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(PersistentManager), "SaveSnapShot")]
    private static bool ProtectOutgoingRoom() => _captureOnly ||
        (!_skipOutgoingRoom && Main.Multiplayer?.SpectatorCameraManager?.IsViewingOtherRoom != true);

    [HarmonyPrefix]
    [HarmonyPatch(typeof(PersistentManager), "SaveGame_Internal")]
    private static bool ProtectPersonalSlot(ref bool __result)
    {
        var spectator = Main.Multiplayer?.SpectatorCameraManager;
        if (_writingPersonal || (!_captureOnly && !Ready && !_skipOutgoingRoom &&
            spectator?.IsViewingOtherRoom != true && spectator?.IsChangingView != true))
            return true;
        __result = true;
        return false;
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(PersistentManager), "OnLevelLoaded")]
    private static void AllowRoomCapture(Framework.FrameworkCore.Level __1)
    {
        if (Ready || _loadingSelectedSlot || __1?.LevelName == _returnRoom || __1?.LevelName == "MainMenu")
        {
            _skipOutgoingRoom = false;
            _loadingSelectedSlot = false;
        }
        if (Ready)
            Core.Input?.SetBlocker(ArrivalBlocker, Main.Multiplayer.NetworkManager.IsArriving);
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(PersistentManager), "CheckAndApplyBeadFix")]
    private static bool DeferSlotMigration() => !Ready && !_skipOutgoingRoom;

    [HarmonyPrefix]
    [HarmonyPatch(typeof(PersistentManager), nameof(PersistentManager.LoadGameWithOutRespawn))]
    private static void BeforeNativeSlotLoad()
    {
        if (Ready || HasPendingWorld || IsReturning)
        {
            Main.Multiplayer.PrepareNativeSaveChange();
            _loadingSelectedSlot = _skipOutgoingRoom;
        }
    }
}
