#if COOP_DEBUG_TOOLS
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using Blasphemous.ModdingAPI;
using Gameplay.GameControllers.Bosses.Amanecidas;
using Gameplay.GameControllers.Bosses.BejeweledSaint.Attack;
using Gameplay.GameControllers.Bosses.BurntFace.Rosary;
using Gameplay.GameControllers.Bosses.Quirce.Attack;
using Gameplay.GameControllers.Bosses.Snake;
using Gameplay.GameControllers.Effects.Player.GhostTrail;
using Gameplay.GameControllers.Entities;
using Gameplay.GameControllers.Entities.Weapon;
using Gameplay.GameControllers.Environment.Traps.FireTrap;
using HarmonyLib;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client;

// Times CPU work, including nested callbacks. These are not GPU timings.
// No renderer enumeration, scene searches or per-instance logging here.
[HarmonyPatch]
internal static class CoopVfxTiming
{
    private static CoopFrameTiming.Timing _launch, _beamWeapon, _area, _weapon, _simple, _trail, _trap;
    internal static CoopFrameTiming.Timing Playback, PlayerEffects;
    internal static int SpriteScans;
    private static int _active, _peak, _beamFrames, _otherFrames;
    private static float _beamSeconds, _otherSeconds;
    private static bool _monitor, _previousActive, _havePrevious;

    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.DeclaredMethod(typeof(TileableBeamLauncher), "LaunchBeam");
        yield return AccessTools.DeclaredMethod(typeof(BeamLauncher), "LaunchBeam");
        yield return AccessTools.DeclaredMethod(typeof(Weapon), "Update");
        yield return AccessTools.DeclaredMethod(typeof(SimpleVFX), "Update");
        yield return AccessTools.DeclaredMethod(typeof(GhostTrailGenerator), "OnUpdate");
        yield return AccessTools.DeclaredMethod(typeof(ElmFireTrap), "Update");
    }

    [HarmonyPriority(Priority.First)]
    private static void Prefix(out long __state) =>
        __state = _monitor ? Stopwatch.GetTimestamp() : 0;

    private static void Postfix(Component __instance, long __state)
    {
        if (__state == 0) return;
        switch (__instance)
        {
            case TileableBeamLauncher tiled:
                _launch.Add(__state);
                var sprite = tiled.bodySprite;
                if (sprite != null && sprite.enabled && sprite.gameObject.activeInHierarchy && sprite.sprite != null)
                    _active++;
                break;
            case BeamLauncher segmented:
                _launch.Add(__state);
                if (segmented.beamParts != null)
                    foreach (var piece in segmented.beamParts)
                        if (piece != null && piece.activeInHierarchy) { _active++; break; }
                break;
            case SnakeBeamAttack or BurntFaceBeamAttack or AmanecidaBeamAttack or BejeweledDivineBeam:
                _beamWeapon.Add(__state);
                break;
            case BossSpawnedAreaAttack:
                _area.Add(__state);
                break;
            case Weapon:
                _weapon.Add(__state);
                break;
            case GhostTrailGenerator:
                _trail.Add(__state);
                break;
            case SimpleVFX:
                _simple.Add(__state);
                break;
            case ElmFireTrap:
                _trap.Add(__state);
                break;
        }
    }

    internal static void EndFrame(float dt)
    {
        _launch.EndFrame();
        _beamWeapon.EndFrame();
        _area.EndFrame();
        _weapon.EndFrame();
        _simple.EndFrame();
        _trail.EndFrame();
        _trap.EndFrame();
        Playback.EndFrame();
        PlayerEffects.EndFrame();

        // The elapsed time belongs to the preceding frame. Active geometry
        // does not guarantee that the camera saw it or that it was opaque.
        if (_havePrevious)
        {
            if (_previousActive) { _beamFrames++; _beamSeconds += dt; }
            else { _otherFrames++; _otherSeconds += dt; }
        }
        _havePrevious = true;
        _previousActive = _active > 0;
        _peak = Mathf.Max(_peak, _active);
        _active = 0;
    }

    private static string Average(int count, float seconds) =>
        count == 0 ? "n/a" : $"{count}/{1000f * seconds / count:F2}";

    internal static void Report(string room, int frames)
    {
        ModLog.Info($"[CoopVfxTiming] room={room} beamOn={Average(_beamFrames, _beamSeconds)} " +
            $"beamOff={Average(_otherFrames, _otherSeconds)} peakLaunchers={_peak} " +
            $"launchMs={_launch.Milliseconds(frames)} beamWeaponMs={_beamWeapon.Milliseconds(frames)} " +
            $"areaMs={_area.Milliseconds(frames)} otherWeaponMs={_weapon.Milliseconds(frames)} " +
            $"simpleMs={_simple.Milliseconds(frames)} trailMs={_trail.Milliseconds(frames)} " +
            $"trapMs={_trap.Milliseconds(frames)} playbackMs={Playback.Milliseconds(frames)} " +
            $"playerFxMs={PlayerEffects.Milliseconds(frames)} spriteScans={SpriteScans}");
        ResetWindow();
    }

    private static void ResetWindow()
    {
        _launch = _beamWeapon = _area = _weapon = _simple = _trail = _trap = default;
        PlayerEffects = Playback = default;
        _peak = _beamFrames = _otherFrames = SpriteScans = 0;
        _beamSeconds = _otherSeconds = 0f;
    }

    internal static void SetRoom(bool active)
    {
        _monitor = active;
        ResetWindow();
        _active = 0;
        _previousActive = _havePrevious = false;
    }
}
#endif
