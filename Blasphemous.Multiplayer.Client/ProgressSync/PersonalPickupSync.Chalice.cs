using System;
using System.Collections.Generic;
using System.Linq;
using Framework.Managers;
using Gameplay.GameControllers.Entities;
using Gameplay.GameControllers.Penitent;
using HarmonyLib;
using Tools.Items;
using Flags = Framework.Managers.EventManager.FlagPersistenceData;
using InventoryData = Framework.Managers.InventoryManager.InventoryPersistenceData;

namespace Blasphemous.Multiplayer.Client.ProgressSync;

internal static partial class PersonalPickupSync
{
    // Only the passage is a world event. The three kills and the active item belong to the carrier.
    private const string ChaliceCompleted = ChaliceEffect.FLAGNAME_PUZZLE_COMPLETED;
    private static readonly HashSet<string> ChaliceIds = new(StringComparer.OrdinalIgnoreCase)
        { ChaliceEffect.FIRST_CHALICE_ID, ChaliceEffect.SECOND_CHALICE_ID, ChaliceEffect.THIRD_CHALICE_ID };
    // D01Z05S23 checks these independently. QI76 represents either one or two kills.
    private static readonly HashSet<string> ChaliceFlags = new(ChaliceIds.Select(id => id + "_OWNED"),
        StringComparer.OrdinalIgnoreCase) { "ISABEL_CHALICE_DEAD", "ROLLER_CHALICE_DEAD", "LIONHEAD_CHALICE_DEAD" };

    internal static bool IsChalice(string id) => ChaliceIds.Contains(id);

    private static void PrepareGuestChalice(Flags personal, Flags host, IEnumerable<string> inventory, List<string> items)
    {
        if (FlagSet(host?.flags, ChaliceCompleted))
            return;
        // The active stage is reversible and must never enter the cumulative EarnedItems set.
        string stage = FlagSet(personal?.flags, ChaliceCompleted) ? null : inventory.FirstOrDefault(IsChalice);
        if (stage != null)
            items.Add(stage);
        foreach (string flag in ChaliceFlags)
        {
            CopyPersonalFlag(stage == null ? null : personal?.flags, host?.flags, flag);
            CopyPersonalFlag(stage == null ? null : personal?.flagsPreserve, host?.flagsPreserve, flag);
        }
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(ChaliceEffect), "OnEntityDead")]
    private static bool OnlyLocalChaliceDeath(Entity __0) =>
        __0 is not Penitent player || Main.Multiplayer?.NetworkManager?.IsConnected != true ||
        player == Core.Logic?.Penitent;

    private static bool MergeChalice(Flags personal, Flags session, InventoryData inventory)
    {
        // A completed shared puzzle or an intermediate Remove/Add must not consume the solo item.
        var items = _personalInventory?.ownQuestItems;
        if (items == null || FlagSet(personal.flags, ChaliceCompleted) || FlagSet(session.flags, ChaliceCompleted) ||
            inventory?.ownQuestItems?.FirstOrDefault(IsChalice) is not string stage)
            return false;

        bool changed = items.Count(IsChalice) != 1 || !items.Contains(stage, StringComparer.OrdinalIgnoreCase);
        if (changed)
        {
            items.RemoveAll(IsChalice);
            items.Add(stage);
        }

        // The second kill changes only a flag. A native death or teleport clears all three.
        foreach (string flag in ChaliceFlags)
        {
            changed |= MergePersonalFlag(session.flags, personal.flags, flag);
            changed |= MergePersonalFlag(session.flagsPreserve, personal.flagsPreserve, flag);
        }
        return changed;
    }
}
