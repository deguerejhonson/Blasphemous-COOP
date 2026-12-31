#if COOP_DEBUG_TOOLS
using Blasphemous.ModdingAPI;
using Framework.Managers;
using Gameplay.UI.Others.MenuLogic;
using HarmonyLib;
using System.Collections.Generic;

namespace Blasphemous.Multiplayer.Client.ProgressSync.Helpers;

// Observe the native menu only. SkillManager owns validation, payment and unlocks.
[HarmonyPatch]
internal static class SwordSkillDiagnostics
{
    private static bool Connected => Main.Multiplayer?.NetworkManager?.IsConnected == true;

    // The network is still in Arriving here, so Connected would suppress both samples.
    internal static void LogSteamArrival(string stage)
    {
        var manager = Core.SkillManager;
        if (manager == null || Core.Logic?.Penitent?.Stats == null)
            return;
        ModLog.Info($"[CoopSkills] steamArrival={stage} room={Core.LevelManager?.currentLevel?.LevelName} " +
            $"level={manager.GetCurrentMeaCulpa()} tears={manager.GetPurgePoints()} locked={manager.GetLockedSkillsNumber()}");
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(NewInventoryWidget), nameof(NewInventoryWidget.ShowSkills))]
    private static void OnOpen(NewInventoryWidget __instance, bool __0)
    {
        if (!__0 || !Connected)
            return;

        ModLog.Info($"[CoopSkills] room={Core.LevelManager?.currentLevel?.LevelName} " +
            $"menu={__instance.currentlyActive} level={Core.SkillManager.GetCurrentMeaCulpa()} " +
            $"tears={Core.SkillManager.GetPurgePoints()} locked={Core.SkillManager.GetLockedSkillsNumber()}");
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(NewInventory_LayoutSkill), nameof(NewInventory_LayoutSkill.SelectSkill))]
    private static void OnSelection(int __0, bool ___inEditMode, List<NewInventory_Skill> ___cachedSkills)
    {
        if (!Connected || ___cachedSkills == null || __0 < 0 || __0 >= ___cachedSkills.Count)
            return;

        var slot = ___cachedSkills[__0];
        if (slot == null)
            return;
        string id = slot.GetSkillId();
        var manager = Core.SkillManager;
        var skill = string.IsNullOrEmpty(id) ? null : manager.GetSkill(id);
        if (skill == null)
            return;

        ModLog.Info($"[CoopSkills] selected={id} edit={___inEditMode} unlocked={skill.unlocked} " +
            $"level={manager.GetCurrentMeaCulpa()}/{skill.tier} parent={skill.GetParentSkill()} " +
            $"requirements={manager.CanUnlockSkillNoCheckPoints(id)} tears={manager.GetPurgePoints()}/{skill.cost} " +
            $"canBuy={manager.CanUnlockSkill(id)}");
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(SkillManager), nameof(SkillManager.UnlockSkill))]
    private static void OnPurchase(string __0, bool __1, bool __result)
    {
        if (Connected && !__1)
            ModLog.Info($"[CoopSkills] purchase={__0} success={__result} tears={Core.SkillManager.GetPurgePoints()}");
    }
}
#endif
