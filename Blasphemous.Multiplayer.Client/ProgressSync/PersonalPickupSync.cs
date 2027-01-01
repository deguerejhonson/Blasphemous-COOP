using System;
using System.Collections.Generic;
using System.Linq;
using Blasphemous.ModdingAPI;
using Framework.Inventory;
using Framework.Managers;
using Gameplay.GameControllers.Entities;
using HarmonyLib;
using Tools.Level;
using UnityEngine;
using InventoryData = Framework.Managers.InventoryManager.InventoryPersistenceData;
using ItemType = Framework.Managers.InventoryManager.ItemType;
using NativeData = Framework.Managers.PersistentManager.PersistentData;
using NativeSnapshot = Framework.Managers.PersistentManager.SnapShot;
using Chest = Tools.Level.Interactables.Chest;
using ScenePickup = global::CollectibleItem;
using Object = UnityEngine.Object;

namespace Blasphemous.Multiplayer.Client.ProgressSync;

[HarmonyPatch]
internal static partial class PersonalPickupSync
{
    // Native inventory assets share a display name but use a different item ID for each vessel.
    internal static readonly string[] VesselIds = { "QI41", "QI45", "QI46", "QI47", "QI48", "QI49", "QI50", "QI51" };
    private static readonly HashSet<string> VesselItems = new(VesselIds, StringComparer.OrdinalIgnoreCase);
    private static readonly string[] VesselFlags = VesselIds.Select(id => id + "_USED")
        .Concat(new[] { "QI49_BOUGHT_AT_CANDELARIA" }).ToArray();
    private static readonly HashSet<string> PersonalFlags = new(VesselFlags, StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, HashSet<string>> VisitedPickupSources = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, Dictionary<string, NativeData>> ConsumedPickupSources = new();

    internal static readonly HashSet<string> KnotIds = new(StringComparer.OrdinalIgnoreCase)
        { "QI44", "QI52", "QI53", "QI54", "QI55", "QI56" };
    private static readonly Dictionary<string, string> UpgradeSources = new(StringComparer.Ordinal);
    private static InventoryData _personalInventory;

    internal static void ClearPickupSources()
    {
        VisitedPickupSources.Clear();
        ConsumedPickupSources.Clear();
        UpgradeSources.Clear();
        _personalInventory = null;
        ResetExchanges();
    }

    internal static readonly HashSet<string> QuicksilverIds = new(StringComparer.OrdinalIgnoreCase)
        { "QI101", "QI102", "QI103", "QI104", "QI105" };
    private static readonly string[] ThornStages = { "QI31", "QI32", "QI33", "QI34", "QI35", "QI79", "QI80", "QI81" };
    private static readonly string[] RedWax = { "RB17", "RB18", "RB19" };
    private static readonly string[] BlueWax = { "RB24", "RB25", "RB26" };
    private static readonly string[] GuiltBeads = { "RB38", "RB39", "RB40", "RB41" };
    private static readonly string[][] BeadStages = { RedWax, BlueWax, GuiltBeads };
    private static readonly HashSet<string> UpgradeItems = new(QuicksilverIds.Concat(ThornStages).Concat(KnotIds), StringComparer.OrdinalIgnoreCase);
    // Flask count, healing and bead slots are committed with the corresponding exchange.
    private static readonly EntityStats.StatsTypes[] PersonalStatUpgrades =
    {
        EntityStats.StatsTypes.Life, EntityStats.StatsTypes.Fervour,
        EntityStats.StatsTypes.MeaCulpa, EntityStats.StatsTypes.Strength
    };
    private static readonly string[] PersonalNpcFlagPrefixes =
    {
        "NACIMIENTO_", "CANDELARIA_", "JAILED_"
    };

    internal static bool IsPersonalQuestItem(string id) => IsVessel(id) || UpgradeItems.Contains(id);

    internal static bool IsVessel(string id) => VesselItems.Contains(id);
    internal static bool IsVesselFlag(string flag) => PersonalFlags.Contains(flag) || IsPersonalNpcFlag(flag);

    internal static bool IsPersonalQuestSceneFlag(string flag) =>
        flag != null && (PersonalFlags.Contains(flag) || ChaliceFlags.Contains(flag) ||
            flag.Equals("REDENTO_QI54_USED", StringComparison.OrdinalIgnoreCase) ||
            flag.StartsWith("CANDLE_RED_", StringComparison.OrdinalIgnoreCase) ||
            flag.StartsWith("CANDLE_BLUE_", StringComparison.OrdinalIgnoreCase) ||
            flag.StartsWith("BAPTISMAL_", StringComparison.OrdinalIgnoreCase) ||
            flag.StartsWith("DAGGER_ENCOUNTER_", StringComparison.OrdinalIgnoreCase) ||
            flag.StartsWith("NACIMIENTO_OFFERING_", StringComparison.OrdinalIgnoreCase) ||
            flag.Equals("DEOSGRACIAS_CUTSCENE_PLAYED", StringComparison.OrdinalIgnoreCase) ||
            flag.Equals("DAGGER_CUTSCENE_FINISHED", StringComparison.OrdinalIgnoreCase) ||
            flag.Equals("MEACULPA_CUTSCENE_PLAYED", StringComparison.OrdinalIgnoreCase) ||
            flag.StartsWith("SWORD_UPGRADED_MC", StringComparison.OrdinalIgnoreCase) ||
            (flag.Length == "CONFESSOR_1_ARENACOMPLETED".Length &&
             flag.StartsWith("CONFESSOR_", StringComparison.OrdinalIgnoreCase) &&
             flag[10] >= '1' && flag[10] <= '7' &&
             flag.EndsWith("_ARENACOMPLETED", StringComparison.OrdinalIgnoreCase)));

    private static bool IsPersonalNpcFlag(string flag) =>
        flag != null && (IsPersonalQuestSceneFlag(flag) ||
            PersonalNpcFlagPrefixes.Any(prefix => flag.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) ||
            (flag.StartsWith("RB", StringComparison.OrdinalIgnoreCase) &&
             flag.EndsWith("_BOUGHT_AT_CANDELARIA", StringComparison.OrdinalIgnoreCase)));

    internal static string[] PrepareGuestInventory(NativeSnapshot personal, NativeSnapshot host,
        IEnumerable<string> hostQuestItems, IEnumerable<string> personalQuestItems)
    {
        var personalFlags = GetFlags(personal);
        var hostFlags = GetFlags(host);
        var personalFlagIds = VesselFlags
            .Concat(PersonalShopFlags(personalFlags)).Concat(PersonalShopFlags(hostFlags))
            .Concat(InventoryOwnershipFlags())
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (string flag in personalFlagIds.ToArray())
        {
            CopyPersonalFlag(personalFlags?.flags, hostFlags?.flags, flag);
            CopyPersonalFlag(personalFlags?.flagsPreserve, hostFlags?.flagsPreserve, flag);
        }

        var personalItems = personalQuestItems.Where(id => IsPersonalQuestItem(id) &&
            (!IsVessel(id) || !FlagSet(personalFlags?.flags, id + "_USED")))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        KeepHighestStage(personalItems, ThornStages);
        EarnedItems.UnionWith(personalItems);
        PrepareGuestChalice(personalFlags, hostFlags, personalQuestItems, personalItems);
        return hostQuestItems.Where(id => !IsPersonalQuestItem(id) && !IsChalice(id)).Concat(personalItems).ToArray();
    }

    // Steam sends only world managers. Seed the first room locally, since the outgoing
    // room save is suppressed and the game will instantiate a new Penitent.
    internal static void PrepareGuestUpgrades(NativeSnapshot personal, NativeSnapshot session)
    {
        string statsId = Core.Logic.Penitent.Stats.GetPersistenID();
        string skillsId = Core.SkillManager.GetPersistenID();
        if (!personal.commonElements.TryGetValue(statsId, out var savedStats) ||
            savedStats is not EntityStats.StatsPersistenceData stats ||
            stats.permanetBonus == null || stats.currentValues == null ||
            !stats.permanetBonus.ContainsKey(EntityStats.StatsTypes.MeaCulpa) ||
            !stats.currentValues.ContainsKey(EntityStats.StatsTypes.Purge) ||
            !personal.commonElements.TryGetValue(skillsId, out var savedSkills) ||
            savedSkills is not SkillManager.SkillsPersistenceData skills || skills.Skills == null)
            throw new InvalidOperationException("Missing personal stats or skills for Steam arrival.");

        _personalInventory = personal.commonElements.Values.OfType<InventoryData>().FirstOrDefault();
        BeginExchanges(statsId, stats);
        // Keep mutable session data separate from the original slot restored on disconnect.
        session.commonElements[statsId] = new EntityStats.StatsPersistenceData
        {
            permanetBonus = new Dictionary<EntityStats.StatsTypes, float>(stats.permanetBonus),
            currentValues = new Dictionary<EntityStats.StatsTypes, float>(stats.currentValues)
        };
        session.commonElements[skillsId] = new SkillManager.SkillsPersistenceData
        {
            Skills = new Dictionary<string, bool>(skills.Skills, skills.Skills.Comparer)
        };
    }

    private static IEnumerable<string> InventoryOwnershipFlags()
    {
        return InventoryManager.GetAllRelicsId().Concat(InventoryManager.GetAllBeadsId()).Concat(InventoryManager.GetAllPrayersId())
            .Concat(InventoryManager.GetAllSwordsId()).Concat(InventoryManager.GetAllCollectibleItemsId())
            .Select(id => id + "_OWNED");
    }

    private static IEnumerable<string> PersonalShopFlags(EventManager.FlagPersistenceData flags) =>
        (flags?.flags?.Keys.AsEnumerable() ?? Enumerable.Empty<string>())
        .Concat(flags?.flagsPreserve?.Keys.AsEnumerable() ?? Enumerable.Empty<string>())
        .Where(flag => !ChaliceFlags.Contains(flag) && IsPersonalNpcFlag(flag));

    private static void CopyPersonalFlag(Dictionary<string, bool> personal, Dictionary<string, bool> host, string flag)
    {
        if (host == null)
            return;
        if (personal != null && personal.TryGetValue(flag, out bool value))
            host[flag] = value;
        else
            host.Remove(flag);
    }

    internal static bool MergePersonalUpgrades(NativeSnapshot personal, NativeSnapshot captured, InventoryData inventory)
    {
        bool changed = false;
        var flags = GetFlags(personal);
        if (flags?.flags == null || Core.Events == null)
            return false;

        var sessionFlags = captured != null ? GetFlags(captured) :
            Core.Events.GetCurrentPersistentState(string.Empty, true) as EventManager.FlagPersistenceData;
        if (sessionFlags?.flags == null)
            return false;
        changed |= MergeChalice(flags, sessionFlags, inventory);
        var personalFlagIds = PersonalShopFlags(sessionFlags).Concat(InventoryOwnershipFlags())
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (string flag in personalFlagIds)
        {
            // The native FSM sets usage/offer flags before delivering these upgrades.
            if (IsExchangeFlag(flag))
                continue;
            if (RequiresReward(flag))
            {
                if (FlagSet(sessionFlags.flags, flag) && !FlagSet(flags.flags, flag))
                    RewardFlags.Add(flag);
                continue;
            }
            changed |= MergePersonalFlag(sessionFlags?.flags, flags.flags, flag);
            changed |= MergePersonalFlag(sessionFlags?.flagsPreserve, flags.flagsPreserve, flag);
        }

        if (_personalInventory != null)
            changed |= CommitRewardFlags(personal, _personalInventory);

        var stats = Core.Logic?.Penitent?.Stats;
        NativeData current = null;
        if (captured == null)
            current = stats?.GetCurrentPersistentState(string.Empty, true);
        else if (stats != null)
            captured.commonElements.TryGetValue(stats.GetPersistenID(), out current);
        if (current is EntityStats.StatsPersistenceData sessionStats &&
            personal.commonElements.TryGetValue(stats.GetPersistenID(), out var saved) &&
            saved is EntityStats.StatsPersistenceData personalStats)
        {
            foreach (var stat in PersonalStatUpgrades)
                changed |= CopyPersonalStatUpgrade(personalStats, sessionStats, stat);
        }
        return changed;
    }

    private static bool MergePersonalFlag(Dictionary<string, bool> source, Dictionary<string, bool> target, string flag)
    {
        if (source == null || target == null || !source.TryGetValue(flag, out bool value) ||
            (target.TryGetValue(flag, out bool previous) && previous == value))
            return false;
        target[flag] = value;
        return true;
    }

    private static bool CopyPersonalStatUpgrade(EntityStats.StatsPersistenceData personal, EntityStats.StatsPersistenceData session,
        EntityStats.StatsTypes stat)
    {
        if (personal.permanetBonus == null || session.permanetBonus == null ||
            !session.permanetBonus.TryGetValue(stat, out float latest) ||
            (personal.permanetBonus.TryGetValue(stat, out float before) && before == latest))
            return false;

        // A disconnect during a room load can expose the new body's default stats.
        if (latest < before)
            return false;
        personal.permanetBonus[stat] = latest;
        return true;
    }

    private static EventManager.FlagPersistenceData GetFlags(NativeSnapshot snapshot) =>
        Core.Events != null && snapshot.commonElements.TryGetValue(Core.Events.GetPersistenID(), out var state)
            ? state as EventManager.FlagPersistenceData : null;

    private static bool FlagSet(Dictionary<string, bool> flags, string flag) =>
        flags != null && flags.TryGetValue(flag, out bool value) && value;

    private static bool IsPersonalInventoryType(ItemType type) =>
        type is ItemType.Relic or ItemType.Bead or ItemType.Prayer or ItemType.Sword or ItemType.Collectible;

    private static string PersonalReward(Interactable pickup)
    {
        var legacy = pickup.GetComponentInChildren<InteractableInvAdd>(true);
        if (legacy != null && (IsPersonalInventoryType(legacy.itemType) || IsPersonalQuestItem(legacy.item)))
            return legacy.item;
        var equipment = pickup.GetComponentInChildren<InteractableInventoryAdd>(true);
        if (equipment != null && (IsPersonalInventoryType(equipment.itemType) || IsPersonalQuestItem(equipment.item)))
            return equipment.item;
        var quest = pickup.GetComponentInChildren<InteractableInventoryAddQuestItem>(true);
        return quest != null && IsPersonalQuestItem(quest.questItem) ? quest.questItem : null;
    }

    // A source may finish animating before OnUsePost has delivered its reward.
    // Only persist the consumed state once the personal inventory has the item.
    private static bool RewardReceived(string item)
    {
        if (IsPersonalQuestItem(item))
            return EarnedItems.Contains(item);
        if (_personalInventory == null)
            return false;
        bool Has(List<string> owned) => owned != null && owned.Contains(item, StringComparer.OrdinalIgnoreCase);
        return Has(_personalInventory.ownRellics) || Has(_personalInventory.ownBeads) ||
            Has(_personalInventory.ownPrayers) || Has(_personalInventory.ownCollectibleItems) ||
            Has(_personalInventory.ownSwords) || HasHigherBead(_personalInventory.ownBeads, item);
    }

    internal static void RestorePersonalPickupSources(NativeSnapshot personal, NativeSnapshot session, string room)
    {
        string key = room.ToLowerInvariant();
        if (VisitedPickupSources.ContainsKey(key))
            return;

        var sources = new HashSet<string>(StringComparer.Ordinal);
        VisitedPickupSources.Add(key, sources);
        personal.sceneElements.TryGetValue(key, out var personalRoom);
        session.sceneElements.TryGetValue(key, out var sessionRoom);

        var pickups = Object.FindObjectsOfType<ScenePickup>().Cast<Interactable>()
            .Concat(Object.FindObjectsOfType<Chest>().Cast<Interactable>());
        foreach (var pickup in pickups)
        {
            if (!BreakableSyncManager.IsRoomLayer(room, pickup.gameObject.scene.name))
                continue;
            string item = PersonalReward(pickup);
            if (string.IsNullOrEmpty(item))
                continue;
            string id = pickup.GetPersistenID();
            if (string.IsNullOrEmpty(id))
                continue;
            sources.Add(id);
            UpgradeSources[key + "/" + id] = item;
            if (personalRoom != null && personalRoom.TryGetValue(id, out var state))
            {
                // Only offer a missing pickup again if no exchange could have consumed it.
                // Leave the original slot alone until the native interaction grants it.
                if (IsConsumed(state) && CanReopen(item, personal))
                {
                    sessionRoom?.Remove(id);
#if COOP_DEBUG_TOOLS
                    string tag = KnotIds.Contains(item) ? "CoopKnots" : "CoopUpgrade";
                    ModLog.Info($"[{tag}] Reopened {item} room={room}");
#endif
                    continue;
                }
                if (sessionRoom == null)
                    session.sceneElements.Add(key, sessionRoom = new Dictionary<string, NativeData>());
                sessionRoom[id] = state;
            }
            else
                sessionRoom?.Remove(id);
        }
    }

    internal static bool MergeRecordedPickups(NativeSnapshot personal)
    {
        bool changed = false;
        foreach (var scene in ConsumedPickupSources)
            foreach (var pickup in scene.Value)
                changed |= CopyConsumedPickup(personal, scene.Key, pickup.Key, pickup.Value);
        return changed;
    }

    internal static bool MergePersonalPickupSources(NativeSnapshot personal, NativeSnapshot session, bool inspectLiveRoom)
    {
        bool changed = MergeRecordedPickups(personal);
        if (session == null)
            return changed;

        string room = Core.LevelManager?.currentLevel?.LevelName;
        string currentRoom = room?.ToLowerInvariant();
        // The outgoing native snapshot already contains the room. Scan live objects
        // only on disconnect, when the player may still be in the pickup room.
        if (inspectLiveRoom && currentRoom != null && VisitedPickupSources.TryGetValue(currentRoom, out var currentSources))
        {
            var pickups = Resources.FindObjectsOfTypeAll<ScenePickup>().Cast<Interactable>()
                .Concat(Resources.FindObjectsOfTypeAll<Chest>().Cast<Interactable>());
            foreach (var pickup in pickups)
            {
                var layer = pickup.gameObject.scene;
                if (!layer.isLoaded || !BreakableSyncManager.IsRoomLayer(room, layer.name) || !pickup.Consumed)
                    continue;
                string id = pickup.GetPersistenID();
                if (currentSources.Contains(id))
                    changed |= CopyConsumedPickup(personal, currentRoom, id, pickup.GetCurrentPersistentState(string.Empty, false));
            }
        }

        foreach (var roomSources in VisitedPickupSources)
        {
            if (!session.sceneElements.TryGetValue(roomSources.Key, out var states))
                continue;
            foreach (string id in roomSources.Value)
                if (states.TryGetValue(id, out var state))
                    changed |= CopyConsumedPickup(personal, roomSources.Key, id, state);
        }
        return changed;
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(Interactable), "set_Consumed")]
    private static void RecordConsumedPickup(Interactable __instance, bool __0)
    {
        if (!__0 || !GuestWorldBaseline.Ready || !Main.Multiplayer.NetworkManager.IsConnected ||
            __instance is not (ScenePickup or Chest))
            return;
        var pickup = __instance;
        string room = Core.LevelManager?.currentLevel?.LevelName;
        string key = room?.ToLowerInvariant();
        string id = pickup.GetPersistenID();
        // InteractionEnd clears BeingUsed before setting Consumed.
        if (key == null || string.IsNullOrEmpty(id) ||
            !BreakableSyncManager.IsRoomLayer(room, pickup.gameObject.scene.name) ||
            !VisitedPickupSources.TryGetValue(key, out var sources) || !sources.Contains(id))
            return;

        var state = pickup.GetCurrentPersistentState(string.Empty, false);
        if (!IsConsumed(state))
            return;
        if (!ConsumedPickupSources.TryGetValue(key, out var saved))
            ConsumedPickupSources.Add(key, saved = new Dictionary<string, NativeData>());
        saved[id] = state;
    }

    private static bool CopyConsumedPickup(NativeSnapshot personal, string scene, string id, NativeData state)
    {
        if (!IsConsumed(state) || !UpgradeSources.TryGetValue(scene + "/" + id, out string item) || !RewardReceived(item))
            return false;
        if (!personal.sceneElements.TryGetValue(scene, out var room))
            personal.sceneElements.Add(scene, room = new Dictionary<string, NativeData>());
        if (room.TryGetValue(id, out var before) && IsConsumed(before))
            return false;
        room[id] = state;
        return true;
    }

    internal static bool IsConsumed(NativeData state) =>
        state != null && (AccessTools.Field(state.GetType(), "Consumed") ??
            AccessTools.Field(state.GetType(), "AlreadyUsed"))?.GetValue(state) is true;

    [HarmonyPrefix]
    [HarmonyPatch(typeof(InventoryManager), nameof(InventoryManager.AddBaseObjectOrTears))]
    private static bool ProtectOwnedItem(InventoryManager __instance, BaseInventoryObject __0, ref BaseInventoryObject __result)
    {
        if (!GuestWorldBaseline.Ready || !Main.Multiplayer.NetworkManager.IsConnected || __0 == null ||
            !IsDuplicate(__instance, __0.id, __0.GetItemType()))
            return true;

        // Native reward actions may display the returned asset without a null check.
        __result = __0;
        ModLog.Info($"[CoopSave] Skipped duplicate personal pickup {__0.id} in {Core.LevelManager?.currentLevel?.LevelName}");
        return false;
    }

    // ItemAddition waits for its popup to close. Keep its native execution and
    // intercept the duplicate at AddBaseObjectOrTears instead.
    private static bool IsDuplicate(InventoryManager inventory, string id, ItemType type)
    {
        if (inventory == null || string.IsNullOrEmpty(id))
            return false;
        return type switch
        {
            ItemType.Relic => inventory.IsRelicOwned(id),
            ItemType.Bead => inventory.IsRosaryBeadOwned(id) ||
                HasHigherBead(EarnedBeads, id) || HasHigherBead(_personalInventory?.ownBeads, id),
            ItemType.Prayer => inventory.IsPrayerOwned(id),
            ItemType.Sword => inventory.IsSwordOwned(id),
            ItemType.Collectible => inventory.IsCollectibleItemOwned(id),
            ItemType.Quest => IsPersonalQuestItem(id) &&
                (inventory.IsQuestItemOwned(id) || ExchangedItems.Contains(id) ||
                 HasHigherStage(EarnedItems, ThornStages, id) || Core.Events?.GetFlag(id + "_USED") == true),
            _ => false
        };
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(InventoryManager), nameof(InventoryManager.AddQuestItem), typeof(QuestItem))]
    private static bool ProtectUsedVessel(QuestItem __0, ref bool __result)
    {
        if (!GuestWorldBaseline.Ready || __0 == null || !IsVessel(__0.id) ||
            Core.Events?.GetFlag(__0.id + "_USED") != true)
            return true;
        __result = false;
        return false;
    }
}
