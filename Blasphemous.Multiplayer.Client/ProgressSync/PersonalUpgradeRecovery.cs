using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Blasphemous.ModdingAPI;
using Framework.Managers;
using Gameplay.GameControllers.Entities;
using HarmonyLib;
using GameAttribute = Framework.FrameworkCore.Attributes.Logic.Attribute;
using InventoryData = Framework.Managers.InventoryManager.InventoryPersistenceData;
using NativeSnapshot = Framework.Managers.PersistentManager.SnapShot;
using Stat = Gameplay.GameControllers.Entities.EntityStats.StatsTypes;

namespace Blasphemous.Multiplayer.Client.ProgressSync;

// Operate only on the personal campaign snapshot, before the native LoadSnapShot.
// A flag from an older direct connection is not proof of a personal upgrade.
internal static class PersonalUpgradeRecovery
{
    internal static void TryRecover(NativeSnapshot snapshot, string dataPath, int slot)
    {
        try
        {
            if (Main.Multiplayer?.RandomizerMode != false || slot != PersistentManager.GetAutomaticSlot())
                return;

            var data = snapshot.commonElements;
            var stats = Core.Logic?.Penitent?.Stats;
            if (data == null || stats == null ||
                !data.TryGetValue(Core.Persistence.GetPersistenID(), out var save) ||
                save is not PersistentManager.PersitentPersistenceData state || state.Corrupted ||
                !data.TryGetValue(Core.GameModeManager.GetPersistenID(), out var mode) ||
                mode is not GameModeManager.GameModePersistenceData campaign ||
                campaign.gameMode is not (GameModeManager.GAME_MODES.NEW_GAME or GameModeManager.GAME_MODES.NEW_GAME_PLUS) ||
                !data.TryGetValue(Core.Events.GetPersistenID(), out var events) ||
                events is not EventManager.FlagPersistenceData flags || flags.flags == null ||
                !data.TryGetValue(stats.GetPersistenID(), out var attributes) ||
                attributes is not EntityStats.StatsPersistenceData saved || saved.permanetBonus == null)
                return;

            bool ascended = campaign.gameMode == GameModeManager.GAME_MODES.NEW_GAME_PLUS ||
                campaign.NewGamePlusUpgrades > 0 || state.IsNewGamePlus || state.NewGamePlusUpgrades > 0;
            bool Active(string key) => flags.flags.TryGetValue(key, out bool value) && value;
            int Count(string prefix, int count, string suffix) =>
                Enumerable.Range(1, count).Count(i => Active(prefix + i + suffix));

            var bonuses = new Dictionary<Stat, float>(saved.permanetBonus);
            int Limit(string id, int uses, bool resets)
            {
                int earned = Earned(snapshot, id, resets && ascended);
                if (uses > 0 && earned != uses)
                    ModLog.Info($"[CoopRecovery] slot={slot} {id} uses={uses} personal={earned} NG+={ascended}");
                return Math.Min(uses, earned);
            }

            int sword = Limit("AC24", Count("SWORD_UPGRADED_MC0", 7, ""), false);
            Raise(bonuses, Stat.MeaCulpa, stats.MeaCulpa, sword);
            Raise(bonuses, Stat.Strength, stats.Strength, sword);
            Raise(bonuses, Stat.Life, stats.Life, Limit("AC22", Count("DAGGER_ENCOUNTER_", 6, "_DONE"), true));
            Raise(bonuses, Stat.Fervour, stats.Fervour, Limit("AC23", Count("BAPTISMAL_0", 6, "_USED"), true));

            InventoryData inventory = null, staged = null;
            if (Core.InventoryManager != null &&
                data.TryGetValue(Core.InventoryManager.GetPersistenID(), out var items) &&
                items is InventoryData original && original.ownQuestItems != null)
            {
                inventory = original;
                if (snapshot.sceneElements != null)
                {
                    RecoverSpaces(snapshot, ascended, stats, bonuses, original.ownQuestItems, Active);
                    RecoverFlasks(snapshot, ascended, stats, bonuses, original.ownQuestItems, Active);
                }
                staged = PersonalPickupSync.RecoverStages(original, Active);
            }

            var changes = bonuses.Where(pair => !pair.Value.Equals(saved.permanetBonus[pair.Key]))
                .Select(pair => $"{pair.Key}={saved.permanetBonus[pair.Key]}->{pair.Value}").ToArray();
            if (changes.Length == 0 && staged == null)
                return;

            // Commit only after every check and the entire backup have succeeded.
            // The native loader applies the bonuses and equipment; no reward actions run.
            string backup = BackupSlot(slot, dataPath);
            saved.permanetBonus = bonuses;
            if (staged != null)
            {
                inventory.ownQuestItems = staged.ownQuestItems;
                inventory.ownBeads = staged.ownBeads;
                inventory.wearBeads = staged.wearBeads;
            }
            ModLog.Info($"[CoopRecovery] slot={slot} NG+={ascended} {string.Join(" ", changes)} " +
                $"stages={staged != null} backup={backup}");
        }
        catch (Exception ex)
        {
            // Never interrupt the native load or expose the account directory in logs.
            ModLog.Warn($"[CoopRecovery] Skipped slot={slot} ({ex.GetType().Name})");
        }
    }

    // -1 means ambiguous. Zero must be explicit, especially before reopening a pickup.
    private static int Earned(NativeSnapshot personal, string id, bool resetOnAscension)
    {
        var list = GuestWorldBaseline.PersonalAchievements(personal)?.achievements;
        if (list == null)
            return -1;
        var matches = list.Where(a => a?.Id == id).Take(2).ToArray();
        if (matches.Length != 1)
            return -1;
        var achievement = matches[0];
        float progress = achievement.Progress;
        // The game retains completed achievements across NG+ even when it clears
        // the corresponding stats. Only the sword and its seven altars carry over.
        if (resetOnAscension && (progress == 100f || achievement.PreserveProgressInNewGamePlus))
            return -1;
        int max = id == "AC25" ? 8 : id == "AC24" ? 7 : 6;
        if (progress == 100f)
            return max;
        if (progress == 0f)
            return 0;
        float step = max == 8 ? 12.5f : max == 7 ? 14.3f : 16.67f;
        for (int i = 1; i < max; i++)
            if (Math.Abs(progress - i * step) < 0.001f)
                return i;
        return -1;
    }

    private static float Step(GameAttribute attribute) =>
        (float)AccessTools.Field(typeof(GameAttribute), "_upgradeValue").GetValue(attribute);

    private static void Raise(Dictionary<Stat, float> bonuses, Stat stat, GameAttribute attribute, int target)
    {
        if (target <= 0 || attribute == null || !bonuses.TryGetValue(stat, out float current))
            return;
        // Match the native repeated addition, not Final (equipment and penitences).
        float step = Step(attribute);
        if (!(step > 0f) || float.IsInfinity(step))
            return;
        float bonus = 0f;
        bool standard = false;
        for (int i = 0; i < target; i++)
        {
            standard |= current == bonus;
            bonus += step;
        }
        if (standard && !float.IsInfinity(bonus))
            bonuses[stat] = bonus;
    }

    // These are the UniqueId components on the native pickup/chest in each LOGIC
    // layer. Quicksilver reuses one GUID in five rooms, so both keys are required.
    private static bool Collected(NativeSnapshot personal, string id, Func<string, bool> active)
    {
        bool Used(string room, string guid) =>
            personal.sceneElements.TryGetValue(room, out var objects) && objects != null &&
            objects.TryGetValue(guid, out var state) && PersonalPickupSync.IsConsumed(state);
        const string mercury = "98eafe95-57de-4d04-b28e-1219e7ef39e8";
        return id switch
        {
            "QI44" => Used("d03z03s02", "bc75324e-991c-4e75-993e-8c034bd2d6da"),
            "QI52" => Used("d03z02s12", "068bf48f-48e7-4c15-8e8c-7719368b2bbd"),
            "QI53" => Used("d02z02s11", "475f05b8-1ad8-43f8-92f0-a18b17677f5a"),
            "QI54" => active("REDENTO_QI54_USED"),
            "QI55" => Used("d01z01s03", "5082226e-fcc9-4d90-bed0-9f6d4775fd75"),
            "QI56" => active("TIRSO_LASTREWARD_DONE"),
            "QI41" => Used("d03z02s08", "bc323483-9713-4464-b026-3d54a1fa21f6"),
            "QI45" => Used("d01z05s11", "8ec65451-7b3c-4854-be2b-cb87b7dc0e88"),
            "QI46" => Used("d02z02s03", "f9b2c8a6-6c43-4966-b876-2d93bd0ab095"),
            "QI47" => Used("d03z01s03", "ff8ff2a9-b4b2-48c9-a7a5-ea0b08d6c1eb"),
            "QI48" => Used("d01z04s11", "83d661e0-0523-4dee-8302-aab6da79b6ee"),
            "QI49" => active("QI49_BOUGHT_AT_CANDELARIA"),
            "QI50" => Used("d05z01s05", "dac0e740-251f-40b8-962b-4a1aaac12787"),
            "QI51" => Used("d09z01s02", "84665e48-c2d1-46df-af15-c07c3ee50d89"),
            "QI101" => Used("d01z06s01", mercury),
            "QI102" => Used("d04z01s06", mercury),
            "QI103" => Used("d03z02s15", mercury),
            "QI104" => Used("d05z02s15", mercury),
            "QI105" => Used("d08z03s01", mercury),
            _ => false
        };
    }

    private static void RecoverSpaces(NativeSnapshot personal, bool ascended, EntityStats stats,
        Dictionary<Stat, float> bonuses, List<string> items, Func<string, bool> active)
    {
        int exchanged = Earned(personal, "AC26", ascended);
        if (exchanged <= 0)
            return;
        // AC26 counts exchanges, not individual knots. Never mint or remove a knot.
        int spent = PersonalPickupSync.KnotIds.Count(id => Collected(personal, id, active) &&
            !items.Contains(id, StringComparer.OrdinalIgnoreCase));
        if (spent == exchanged)
            Raise(bonuses, Stat.BeadSlots, stats.BeadSlots, exchanged);
    }

    private static int Offers(Func<string, bool> active)
    {
        int count = 0;
        for (int i = 1; i <= 5; i++)
        {
            if (!active("NACIMIENTO_OFFERING_" + (i == 5 ? "ALL" : i.ToString())))
                continue;
            if (i != count + 1)
                return -1;
            count++;
        }
        return active("NACIMIENTO_DEAD") && count != 5 ? -1 : count;
    }

    private static void RecoverFlasks(NativeSnapshot personal, bool ascended, EntityStats stats,
        Dictionary<Stat, float> bonuses, List<string> items, Func<string, bool> active)
    {
        int filled = Earned(personal, "AC25", ascended);
        int offered = Offers(active);
        if (filled < 0 || offered < 0 || (filled == 0 && offered == 0) ||
            !bonuses.TryGetValue(Stat.Flask, out float count) ||
            !bonuses.TryGetValue(Stat.FlaskHealth, out float healing) ||
            stats.Flask == null || stats.FlaskHealth == null || Step(stats.Flask) != 1f)
            return;

        bool Spent(string id) => Collected(personal, id, active) &&
            !items.Contains(id, StringComparer.OrdinalIgnoreCase);
        // A missing vessel is not a filled flask. Require the exact use flag on
        // every spent vessel and reject outstanding items marked as used.
        foreach (string id in PersonalPickupSync.VesselIds)
            if (active(id + "_USED") != Spent(id))
                return;
        if (PersonalPickupSync.VesselIds.Count(Spent) != filled ||
            PersonalPickupSync.QuicksilverIds.Count(Spent) != offered)
            return;

        // FlaskRemove costs one even when the player spends a starting flask.
        // Repair a missing side only when the other side independently matches.
        int expected = filled - offered;
        float step = Step(stats.FlaskHealth);
        if (expected < -1 || count < -offered || !(step > 0f) || float.IsInfinity(step))
            return;
        float expectedHealing = 0f;
        for (int i = 0; i < offered; i++)
            expectedHealing += step;
        if (count == expected)
            Raise(bonuses, Stat.FlaskHealth, stats.FlaskHealth, offered);
        else if (healing == expectedHealing && count >= -1f && count < expected && count == (int)count)
            bonuses[Stat.Flask] = expected;
    }

    internal static bool MayReopen(NativeSnapshot personal, string id, Dictionary<string, bool> flags,
        float slots, float flasks, float healing)
    {
        if (flags == null || personal.sceneElements == null || Main.Multiplayer?.RandomizerMode != false)
            return false;
        bool Active(string key) => flags.TryGetValue(key, out bool value) && value;
        if (!Collected(personal, id, Active))
            return false;
        // A completed counter from a previous cycle is inconclusive, never zero.
        if (PersonalPickupSync.KnotIds.Contains(id))
            return slots == 0f && !Active("REDENTO_QI54_USED") && !Active("JAILED_QUEST_COMPLETED") &&
                Earned(personal, "AC26", true) == 0;
        if (healing != 0f || Offers(Active) != 0)
            return false;
        int filled = Earned(personal, "AC25", true);
        if (filled < 0 || filled != flasks ||
            PersonalPickupSync.VesselIds.Count(v => Active(v + "_USED")) != filled)
            return false;
        return PersonalPickupSync.QuicksilverIds.Contains(id) || (PersonalPickupSync.IsVessel(id) && filled == 0);
    }

    private static string BackupSlot(int slot, string dataPath)
    {
        // Keep this separate from the game's rotating _backup pair. Copy the
        // companion directory too. A failed copy must abort the repair.
        var source = new DirectoryInfo(dataPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (source.Name != "savegame_" + slot || !source.Exists)
            throw new IOException("The selected save directory is unavailable.");
        string name = source.Name + "-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fffffff", CultureInfo.InvariantCulture);
        string root = Path.Combine(source.Parent.FullName, "BlasphemousCoop-PersonalUpgrades");
        string backup = Path.Combine(root, name);
        Directory.CreateDirectory(backup);
        Tools.FileTools.DirectoryCopy(source.FullName, Path.Combine(backup, source.Name), true, false);
        File.Copy(source.FullName + ".save", Path.Combine(backup, source.Name + ".save"), false);
        return name;
    }
}
