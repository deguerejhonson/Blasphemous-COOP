using System.Collections.Generic;
using Gameplay.GameControllers.Bosses.BossFight;
using Gameplay.GameControllers.Entities;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Blasphemous.Multiplayer.Client.BossSync;

// Index loaded scene components only. The game can enable an inactive second
// phase, change a fight's Boss, or reuse an attack under a different owner.
internal static class BossSceneIndex
{
    static BossSceneIndex()
    {
        // Additive scene replacement can leave the total scene count unchanged.
        SceneManager.sceneLoaded += (_, _) => Reset();
        SceneManager.sceneUnloaded += _ => Reset();
    }

    private static BossFightManager[] _fights;
    private static string _room;
    private static List<AttackArea> _areas;

    internal static void Reset()
    {
        _room = null;
        _fights = null;
        _areas = null;
    }

    internal static BossFightManager[] Fights(string room)
    {
        if (_room != room)
        {
            Reset();
            _room = room;
        }
        if (_fights != null) return _fights;

#if COOP_DEBUG_TOOLS
        CoopFrameTiming.FightScans++;
#endif
        var loaded = new List<BossFightManager>();
        foreach (var fight in Resources.FindObjectsOfTypeAll<BossFightManager>())
            if (fight != null && fight.gameObject.scene.isLoaded)
                loaded.Add(fight);
        // During scene loading an Awake callback can run before isLoaded is true.
        var result = loaded.ToArray();
        if (Framework.Managers.Core.LevelManager?.InsideChangeLevel == false)
            _fights = result;
        return result;
    }

    internal static List<AttackArea> AttackAreas()
    {
        if (_areas == null)
        {
#if COOP_DEBUG_TOOLS
            CoopFrameTiming.AreaScans++;
#endif
            _areas = new List<AttackArea>();
            foreach (var area in Resources.FindObjectsOfTypeAll<AttackArea>())
                if (area != null && area.gameObject.scene.isLoaded)
                    _areas.Add(area);
        }
        return _areas;
    }

    [HarmonyPatch(typeof(BossFightManager), "Awake")]
    private static class FightCreated
    {
        private static void Prefix() => _fights = null;
    }

    [HarmonyPatch(typeof(AttackArea), "Awake")]
    private static class AreaCreated
    {
        private static void Postfix(AttackArea __instance)
        {
            if (_areas != null && !_areas.Contains(__instance))
                _areas.Add(__instance);
        }
    }
}
