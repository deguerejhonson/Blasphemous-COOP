using System;
using System.Collections.Generic;
using System.Linq;
using Blasphemous.ModdingAPI;
using Framework.Inventory;
using Framework.Managers;
using Gameplay.GameControllers.Entities;
using HarmonyLib;
using GameAttribute = Framework.FrameworkCore.Attributes.Logic.Attribute;
using InventoryData = Framework.Managers.InventoryManager.InventoryPersistenceData;
using NativeSnapshot = Framework.Managers.PersistentManager.SnapShot;
using Stat = Gameplay.GameControllers.Entities.EntityStats.StatsTypes;

namespace Blasphemous.Multiplayer.Client.ProgressSync;

internal static partial class PersonalPickupSync
{
    // These sets live for one borrowed world. Absence from an incomplete inventory
    // is never sufficient evidence that the player spent an upgrade item.
    private static readonly HashSet<string> EarnedItems = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> ExchangedItems = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> ConfirmedFlags = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> RewardFlags = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> EarnedBeads = new(StringComparer.OrdinalIgnoreCase);
    private static string _statsId, _pendingVessel, _pendingQuicksilver;
    private static float _knotBonus, _flaskBonus, _healingBonus;
    private static bool _hasFlaskStats, _flasksChanged;

    private static void ResetExchanges()
    {
        EarnedItems.Clear();
        ExchangedItems.Clear();
        ConfirmedFlags.Clear();
        RewardFlags.Clear();
        EarnedBeads.Clear();
        _statsId = _pendingVessel = _pendingQuicksilver = null;
        _knotBonus = -1f;
        _hasFlaskStats = _flasksChanged = false;
    }

    private static void BeginExchanges(string id, EntityStats.StatsPersistenceData stats)
    {
        _statsId = id;
        if (stats.permanetBonus.TryGetValue(Stat.BeadSlots, out float bonus))
            _knotBonus = bonus;
        _hasFlaskStats = stats.permanetBonus.TryGetValue(Stat.Flask, out _flaskBonus) &&
            stats.permanetBonus.TryGetValue(Stat.FlaskHealth, out _healingBonus);
#if COOP_DEBUG_TOOLS
        ModLog.Info($"[CoopKnots] Arrival owned={string.Join(",", EarnedItems.Where(KnotIds.Contains).ToArray())} upgrades={_knotBonus}");
#endif
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(InventoryManager), nameof(InventoryManager.AddQuestItem), typeof(QuestItem))]
    private static void RecordUpgradeItem(QuestItem __0, bool __result)
    {
        if (!__result || !GuestWorldBaseline.Ready || __0 == null || !IsPersonalQuestItem(__0.id))
            return;
        EarnedItems.Add(__0.id);
#if COOP_DEBUG_TOOLS
        string tag = KnotIds.Contains(__0.id) ? "CoopKnots" : "CoopUpgrade";
        ModLog.Info($"[{tag}] Acquired {__0.id} room={Core.LevelManager?.currentLevel?.LevelName}");
#endif
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(InventoryManager), nameof(InventoryManager.RemoveQuestItem), typeof(QuestItem))]
    private static void RecordExchange(QuestItem __0, bool __result)
    {
        if (!__result || !GuestWorldBaseline.Ready || __0 == null || !EarnedItems.Contains(__0.id) ||
            ExchangedItems.Contains(__0.id))
            return;
        string id = __0.id;
        // BeadUpgrade precedes ItemSubstraction. The two flask actions run after it.
        if (IsVessel(id))
            _pendingVessel = id;
        else if (QuicksilverIds.Contains(id))
            _pendingQuicksilver = id;
        else if (KnotIds.Contains(id) && _knotBonus >= 0f &&
            Core.Logic?.Penitent?.Stats?.BeadSlots?.PermanetBonus == _knotBonus + 1f)
        {
            ExchangedItems.Add(id);
            _knotBonus += 1f;
#if COOP_DEBUG_TOOLS
            ModLog.Info($"[CoopKnots] Exchanged {id} upgrades={_knotBonus}");
#endif
        }
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(GameAttribute), nameof(GameAttribute.Upgrade))]
    private static void ConfirmFlaskExchange(GameAttribute __instance)
    {
        if (!GuestWorldBaseline.Ready || !_hasFlaskStats || (_pendingVessel == null && _pendingQuicksilver == null))
            return;
        var stats = Core.Logic?.Penitent?.Stats;
        if (stats?.Flask == null || stats.FlaskHealth == null)
            return;
        float count = stats.Flask.PermanetBonus;
        float healing = stats.FlaskHealth.PermanetBonus;
        string id;
        if (_pendingVessel != null && ReferenceEquals(__instance, stats.Flask) &&
            count == _flaskBonus + 1f && healing == _healingBonus)
        {
            id = _pendingVessel;
            _pendingVessel = null;
            ConfirmedFlags.Add(id + "_USED");
        }
        else if (_pendingQuicksilver != null && ReferenceEquals(__instance, stats.FlaskHealth) &&
            count == _flaskBonus - 1f && healing > _healingBonus)
        {
            id = _pendingQuicksilver;
            _pendingQuicksilver = null;
            // Nacimiento raises his offering flag before removing the material.
            int level = stats.FlaskHealth.GetUpgrades();
            string flag = "NACIMIENTO_OFFERING_" + (level == QuicksilverIds.Count ? "ALL" : level.ToString());
            if (Core.Events?.GetFlag(flag) == true)
                ConfirmedFlags.Add(flag);
            if (level == QuicksilverIds.Count && Core.Events?.GetFlag("NACIMIENTO_DEAD") == true)
                ConfirmedFlags.Add("NACIMIENTO_DEAD");
        }
        else
            return;

        ExchangedItems.Add(id);
        _flasksChanged = true;
        _flaskBonus = count;
        _healingBonus = healing;
#if COOP_DEBUG_TOOLS
        ModLog.Info($"[CoopUpgrade] Exchanged {id} flaskBonus={count} healingBonus={healing}");
#endif
    }

    private static bool IsExchangeFlag(string flag) =>
        (PersonalFlags.Contains(flag) && flag.EndsWith("_USED", StringComparison.OrdinalIgnoreCase)) ||
        flag.StartsWith("NACIMIENTO_OFFERING_", StringComparison.OrdinalIgnoreCase) ||
        flag.Equals("NACIMIENTO_DEAD", StringComparison.OrdinalIgnoreCase);

    private static bool RequiresReward(string flag) =>
        flag.Equals("QI49_BOUGHT_AT_CANDELARIA", StringComparison.OrdinalIgnoreCase) ||
        flag.Equals("DEOSGRACIAS_CUTSCENE_PLAYED", StringComparison.OrdinalIgnoreCase) ||
        flag.StartsWith("CANDLE_RED_", StringComparison.OrdinalIgnoreCase) ||
        flag.StartsWith("CANDLE_BLUE_", StringComparison.OrdinalIgnoreCase) ||
        (flag.StartsWith("CONFESSOR_", StringComparison.OrdinalIgnoreCase) &&
            flag.EndsWith("_ARENACOMPLETED", StringComparison.OrdinalIgnoreCase) && IsPersonalQuestSceneFlag(flag));

    [HarmonyPostfix]
    [HarmonyPatch(typeof(EventManager), nameof(EventManager.SetFlag))]
    private static void RecordRewardFlag(EventManager __instance, string __0, bool __1)
    {
        if (!GuestWorldBaseline.Ready || _statsId == null || string.IsNullOrEmpty(__0) || !RequiresReward(__0))
            return;
        string flag = __instance.GetFormattedId(__0);
        if (__1)
            RewardFlags.Add(flag);
        else
            RewardFlags.Remove(flag);
    }

    private static bool CommitRewardFlags(NativeSnapshot personal, InventoryData inventory)
    {
        var flags = GetFlags(personal)?.flags;
        if (flags == null || RewardFlags.Count == 0)
            return false;

        // A candle or arena can set its flag before the item swap. Commit no
        // more uses than the rank actually reached in this player's inventory.
        bool changed = false;
        foreach (string flag in RewardFlags)
        {
            if (FlagSet(flags, flag))
                continue;
            if (flag == "DEOSGRACIAS_CUTSCENE_PLAYED")
            {
                if (!ThornStages.Any(EarnedItems.Contains))
                    continue;
            }
            else if (flag == "QI49_BOUGHT_AT_CANDELARIA")
            {
                if (!EarnedItems.Contains("QI49"))
                    continue;
            }
            else
            {
                bool arena = flag.StartsWith("CONFESSOR_", StringComparison.Ordinal);
                string[] stages = arena ? ThornStages :
                    flag.StartsWith("CANDLE_RED_", StringComparison.Ordinal) ? RedWax : BlueWax;
                var owned = arena ? inventory.ownQuestItems : inventory.ownBeads;
                if (owned == null)
                    continue;
                int rank = stages.Length - 1;
                while (rank > 0 && !owned.Contains(stages[rank], StringComparer.OrdinalIgnoreCase))
                    rank--;
                int used = 0;
                for (int i = 1; i < stages.Length; i++)
                {
                    string key = arena ? "CONFESSOR_" + i + "_ARENACOMPLETED" :
                        (stages == RedWax ? "CANDLE_RED_" : "CANDLE_BLUE_") + i + "_USED";
                    if (FlagSet(flags, key))
                        used++;
                }
                if (used >= rank)
                    continue;
            }
            flags[flag] = true;
            changed = true;
        }
        return changed;
    }

    private static bool CanReopen(string id, NativeSnapshot personal)
    {
        if (EarnedItems.Contains(id) || ExchangedItems.Contains(id) ||
            !(KnotIds.Contains(id) || IsVessel(id) || QuicksilverIds.Contains(id)) ||
            (!KnotIds.Contains(id) && !_hasFlaskStats))
            return false;
        return PersonalUpgradeRecovery.MayReopen(personal, id, GetFlags(personal)?.flags,
            _knotBonus, _flaskBonus, _healingBonus);
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(InventoryManager), nameof(InventoryManager.AddRosaryBead), typeof(RosaryBead))]
    private static void RecordProgressiveBead(RosaryBead __0, bool __result)
    {
        if (__result && GuestWorldBaseline.Ready && __0 != null &&
            BeadStages.Any(stages => Stage(stages, __0.id) >= 0))
            EarnedBeads.Add(__0.id);
    }

    private static int Stage(string[] stages, string id)
    {
        for (int i = 0; i < stages.Length; i++)
            if (StringComparer.OrdinalIgnoreCase.Equals(stages[i], id))
                return i;
        return -1;
    }

    private static bool HasHigherBead(IEnumerable<string> owned, string id)
    {
        foreach (var stages in BeadStages)
            if (HasHigherStage(owned, stages, id))
                return true;
        return false;
    }

    private static bool HasHigherStage(IEnumerable<string> owned, string[] stages, string id)
    {
        int rank = Stage(stages, id);
        if (rank < 0 || owned == null)
            return false;
        for (int i = rank + 1; i < stages.Length; i++)
            if (owned.Contains(stages[i], StringComparer.OrdinalIgnoreCase))
                return true;
        return false;
    }

    private static bool KeepHighestStage(List<string> owned, string[] stages, string[] equipped = null)
    {
        if (owned == null)
            return false;
        int highest = -1;
        for (int i = stages.Length - 1; i >= 0; i--)
            if (owned.Contains(stages[i], StringComparer.OrdinalIgnoreCase))
            {
                highest = i;
                break;
            }
        if (highest < 0)
            return false;
        bool retained = false;
        bool changed = owned.RemoveAll(id =>
        {
            int rank = Stage(stages, id);
            if (rank != highest)
                return rank >= 0 && rank < highest;
            if (retained)
                return true;
            retained = true;
            return false;
        }) > 0;
        if (equipped != null)
        {
            bool equippedHighest = false;
            for (int i = 0; i < equipped.Length; i++)
            {
                int rank = Stage(stages, equipped[i]);
                if (rank < 0)
                    continue;
                if (rank == highest)
                {
                    if (!equippedHighest)
                    {
                        equippedHighest = true;
                        continue;
                    }
                    equipped[i] = string.Empty;
                    changed = true;
                }
                else if (rank < highest)
                {
                    // ObjectEffect_ChangeItem re-equips the guilt bead. Wax is removed
                    // by ItemSubstraction, which leaves the previous slot empty.
                    bool replace = stages == GuiltBeads && !equipped.Contains(stages[highest], StringComparer.OrdinalIgnoreCase);
                    equipped[i] = replace ? stages[highest] : string.Empty;
                    equippedHighest |= replace;
                    changed = true;
                }
            }
        }
        return changed;
    }

    internal static bool NormalizeBeads(InventoryData inventory)
    {
        bool changed = false;
        foreach (var stages in BeadStages)
            changed |= KeepHighestStage(inventory.ownBeads, stages, inventory.wearBeads);
        return changed;
    }

    // Work on copies until the recovery backup succeeds. Use the same progression
    // order and equipment rules as the guest inventory merge.
    internal static InventoryData RecoverStages(InventoryData saved, Func<string, bool> active)
    {
        if (saved.ownBeads == null || saved.wearBeads == null)
            return null;
        var staged = new InventoryData
        {
            ownQuestItems = new List<string>(saved.ownQuestItems),
            ownBeads = new List<string>(saved.ownBeads),
            wearBeads = (string[])saved.wearBeads.Clone()
        };
        bool changed = false;
        void EnsureBead(string id)
        {
            if (staged.ownBeads.Contains(id, StringComparer.OrdinalIgnoreCase))
                return;
            staged.ownBeads.Add(id);
            changed = true;
        }

        // The guilt bead has no personal counter. An equipped stage is evidence,
        // but deaths or a colleague's open Confessor portals are not.
        foreach (string id in staged.wearBeads)
            if (BeadStages.Any(stages => Stage(stages, id) >= 0))
                EnsureBead(id);

        // Only the final wax beads set an individual ownership flag. Old direct
        // connections could share candle flags, so neither candle alone grants a rank.
        if (active("RB19_OWNED") && active("CANDLE_RED_1_USED") && active("CANDLE_RED_2_USED"))
            EnsureBead(RedWax[2]);
        if (active("RB26_OWNED") && active("CANDLE_BLUE_1_USED") && active("CANDLE_BLUE_2_USED"))
            EnsureBead(BlueWax[2]);
        changed |= NormalizeBeads(staged);

        // Arena completion precedes the return to the statue. Require the native
        // acknowledgement for every completed arena and an existing personal thorn.
        var thorns = staged.ownQuestItems;
        if (active("DEOSGRACIAS_CUTSCENE_PLAYED") &&
            staged.ownBeads.Contains(GuiltBeads[3], StringComparer.OrdinalIgnoreCase) &&
            thorns.Any(id => Stage(ThornStages, id) >= 0))
        {
            int completed = 0;
            for (int i = 1; i < ThornStages.Length; i++)
            {
                bool done = active("CONFESSOR_" + i + "_ARENACOMPLETED");
                if (done != active("CONFESSOR_" + i + "_CHECKITEM"))
                {
                    completed = 0;
                    break;
                }
                if (done)
                    completed++;
            }
            if (completed > 0 && thorns.All(id => Stage(ThornStages, id) < completed))
            {
                thorns.Add(ThornStages[completed]);
                changed = true;
            }
        }
        changed |= KeepHighestStage(thorns, ThornStages);
        return changed ? staged : null;
    }

    internal static bool MergePersonalItems(NativeSnapshot personal, InventoryData inventory, InventoryData session)
    {
        if (inventory.ownQuestItems == null)
            return false;
        if (session?.ownQuestItems != null)
            EarnedItems.UnionWith(session.ownQuestItems.Where(IsPersonalQuestItem));

        bool changed = false;
        if (ExchangedItems.Count > 0 && _statsId != null &&
            personal.commonElements.TryGetValue(_statsId, out var saved) &&
            saved is EntityStats.StatsPersistenceData stats && stats.permanetBonus != null)
        {
            var bonuses = stats.permanetBonus;
            if (_knotBonus >= 0f && bonuses.TryGetValue(Stat.BeadSlots, out float before) && before < _knotBonus)
            {
                bonuses[Stat.BeadSlots] = _knotBonus;
                changed = true;
            }
            if (_flasksChanged && (bonuses[Stat.Flask] != _flaskBonus || bonuses[Stat.FlaskHealth] != _healingBonus))
            {
                bonuses[Stat.Flask] = _flaskBonus;
                bonuses[Stat.FlaskHealth] = _healingBonus;
                changed = true;
            }
            var flags = GetFlags(personal)?.flags;
            if (flags != null)
                foreach (string flag in ConfirmedFlags)
                    if (!FlagSet(flags, flag))
                    {
                        flags[flag] = true;
                        changed = true;
                    }
            changed |= inventory.ownQuestItems.RemoveAll(ExchangedItems.Contains) > 0;
        }

        // The Confessor swaps the old thorn for a higher stage. While only the
        // removal has happened, retain the old stage in the personal slot.
        foreach (string id in EarnedItems)
        {
            if (ExchangedItems.Contains(id) || HasHigherStage(EarnedItems, ThornStages, id) ||
                inventory.ownQuestItems.Contains(id, StringComparer.OrdinalIgnoreCase))
                continue;
            inventory.ownQuestItems.Add(id);
            changed = true;
        }
        changed |= KeepHighestStage(inventory.ownQuestItems, ThornStages);
        if (inventory.ownBeads != null)
            foreach (string id in EarnedBeads)
                if (!HasHigherBead(EarnedBeads, id) &&
                    !inventory.ownBeads.Contains(id, StringComparer.OrdinalIgnoreCase))
                {
                    inventory.ownBeads.Add(id);
                    changed = true;
                }
        changed |= NormalizeBeads(inventory);
        return CommitRewardFlags(personal, inventory) | changed;
    }
}
