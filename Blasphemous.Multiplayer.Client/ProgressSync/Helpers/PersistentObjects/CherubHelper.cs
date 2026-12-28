using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Blasphemous.ModdingAPI;
using Framework.Managers;
using HarmonyLib;
using Newtonsoft.Json;
using Tools.Level.Layout;
using Tools.Level.Utils;
using UnityEngine;
using NativeSnapshot = Framework.Managers.PersistentManager.SnapShot;

namespace Blasphemous.Multiplayer.Client.ProgressSync;

[HarmonyPatch]
internal static class PersonalCherubSync
{
    private const string FlagPrefix = "RESCUED_CHERUB_";
    private static readonly AccessTools.FieldRef<EventManager, Dictionary<string, FlagObject>> LiveFlags =
        AccessTools.FieldRefAccess<EventManager, Dictionary<string, FlagObject>>("flags");
    private static HashSet<string> _guestRescues;
    private static string _guestPath;
    private static bool _dirty;

    internal static bool IsRescueFlag(string flag) =>
        flag?.StartsWith(FlagPrefix, StringComparison.OrdinalIgnoreCase) == true;

    internal static void PrepareGuestSet(NativeSnapshot session, int guestSlot, int? hostSlot)
    {
        FinishGuestSet();
        _guestRescues = new HashSet<string>(StringComparer.Ordinal);
        ulong host = Main.Multiplayer.SteamSessionManager.HostSteamId;
        if (host != 0 && guestSlot >= 0)
        {
            string hostWorld = hostSlot.GetValueOrDefault(-1).ToString(CultureInfo.InvariantCulture);
            _guestPath = Path.Combine(Application.persistentDataPath,
                $"BlasphemousCoop-Cherubs-{host}-{hostWorld}-Slot{guestSlot}.json");
            ReadGuestSet();
        }

        if (session.commonElements.TryGetValue(Core.Events.GetPersistenID(), out var data) &&
            data is EventManager.FlagPersistenceData flags)
        {
            ClearRescueFlags(flags.flags);
            ClearRescueFlags(flags.flagsPreserve);
            foreach (string flag in _guestRescues)
                flags.flags[flag] = true;
        }

        foreach (var room in session.sceneElements.Values)
            foreach (var id in room.Where(pair => pair.Value?.GetType().DeclaringType == typeof(CherubCaptorPersistentObject))
                .Select(pair => pair.Key).ToArray())
                room.Remove(id);
    }

    internal static string[] CapturePersonalFlags() =>
        LiveFlags(Core.Events).Where(entry => IsRescueFlag(entry.Key) && entry.Value.value)
            .Select(entry => entry.Key).ToArray();

    internal static void ApplyGuestFlags() => ApplyRescueFlags(_guestRescues);

    internal static void RestorePersonalFlags(string[] personalFlags) => ApplyRescueFlags(personalFlags);

    private static void ApplyRescueFlags(IEnumerable<string> rescuedFlags)
    {
        if (rescuedFlags == null || Core.Events == null)
            return;

        // Restore the active counter even if the normal world load was interrupted.
        var flags = LiveFlags(Core.Events);
        foreach (var entry in flags)
            if (IsRescueFlag(entry.Key))
                entry.Value.value = false;
        foreach (string flag in rescuedFlags)
        {
            if (!flags.TryGetValue(flag, out var entry))
                flags.Add(flag, entry = new FlagObject { id = flag });
            entry.value = true;
        }
    }

    internal static void RefreshMapCounter(Gameplay.UI.Others.MenuLogic.NewMapMenuWidget widget)
    {
        if (widget.CherubsText != null && Core.Events != null)
            widget.CherubsText.text = $"{CherubCaptorPersistentObject.CountRescuedCherubs()}/" +
                CherubCaptorPersistentObject.TOTAL_NUMBER_OF_CHERUBS_FOR_AC13;
    }

    internal static void FinishGuestSet()
    {
        SaveGuestSet();
        _guestRescues = null;
        _guestPath = null;
        _dirty = false;
    }

    private static void ReadGuestSet()
    {
        try
        {
            string path = File.Exists(_guestPath) ? _guestPath : _guestPath + ".bak";
            if (!File.Exists(path))
                return;
            var saved = JsonConvert.DeserializeObject<string[]>(File.ReadAllText(path));
            if (saved != null)
                _guestRescues.UnionWith(saved.Where(IsCanonicalRescueFlag));
        }
        catch (Exception exception)
        {
            _guestPath = null;
            ModLog.Warn($"[CoopCherub] Could not read the rescues for this host: {exception.Message}");
        }
    }

    private static void SaveGuestSet()
    {
        if (!_dirty || string.IsNullOrEmpty(_guestPath))
            return;
        string staged = _guestPath + ".tmp";
        try
        {
            File.WriteAllText(staged, JsonConvert.SerializeObject(_guestRescues.OrderBy(flag => flag, StringComparer.Ordinal)));
            if (File.Exists(_guestPath))
                File.Replace(staged, _guestPath, _guestPath + ".bak");
            else
                File.Move(staged, _guestPath);
            _dirty = false;
        }
        catch (Exception exception)
        {
            ModLog.Warn($"[CoopCherub] Could not save the rescues for this host: {exception.Message}");
        }
    }

    private static bool IsCanonicalRescueFlag(string flag) =>
        IsRescueFlag(flag) && flag.Length == FlagPrefix.Length + 2 &&
        int.TryParse(flag.Substring(FlagPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out int id) &&
        id >= 1 && id <= CherubCaptorPersistentObject.TOTAL_NUMBER_OF_CHERUBS_FOR_AC13;

    [HarmonyPrefix]
    [HarmonyPatch(typeof(EnemySpawnPoint), nameof(EnemySpawnPoint.CreateEnemy))]
    private static void RestoreGuestRescue(EnemySpawnPoint __instance)
    {
        if (_guestRescues == null || !GuestWorldBaseline.Ready)
            return;
        var source = __instance.GetComponent<CherubCaptorSpawnConfigurator>();
        var cherub = source != null ? source.cherubPersistentObject : null;
        if (cherub == null || !_guestRescues.Contains(cherub.cherubId))
            return;
        cherub.destroyed = true;
        source.DisableCherubSpawn();
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(CherubCaptorPersistentObject), nameof(CherubCaptorPersistentObject.OnCherubKilled))]
    private static void SaveGuestRescue(CherubCaptorPersistentObject __instance)
    {
        if (_guestRescues == null || !GuestWorldBaseline.Ready ||
            !IsCanonicalRescueFlag(__instance.cherubId) || !_guestRescues.Add(__instance.cherubId))
            return;
        _dirty = true;
        SaveGuestSet();
    }

    private static void ClearRescueFlags(Dictionary<string, bool> flags)
    {
        if (flags == null)
            return;

        foreach (string flag in flags.Keys.Where(IsRescueFlag).ToArray())
            flags.Remove(flag);
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(CherubCaptorPersistentObject), "AddProgressToAC13")]
    private static bool KeepHighestCherubAchievementProgress()
    {
        if (!GuestWorldBaseline.Ready)
            return true;

        var achievements = Core.AchievementsManager;
        if (achievements == null)
            return false;

        // Award only the amount by which this world exceeds the previous best.
        int rescued = CherubCaptorPersistentObject.CountRescuedCherubs();
        const int total = CherubCaptorPersistentObject.TOTAL_NUMBER_OF_CHERUBS_FOR_AC13;
        float progress = achievements.CheckAchievementProgress("AC13");
        float earned = rescued * 100f / total;
        if (earned - progress > 0.001f || (rescued == total && progress < 100f))
            achievements.AddAchievementProgress("AC13", earned - progress);
        return false;
    }
}
