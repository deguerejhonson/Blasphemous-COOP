
using System;
using Blasphemous.Multiplayer.Client.Players;
using Framework.Managers;
using Gameplay.GameControllers.Effects.Entity;
using Gameplay.GameControllers.Penitent;
using Gameplay.GameControllers.Penitent.Effects;
using HarmonyLib;
using Tools.Items;
using Tools.Level.Interactables;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.Audio;

[HarmonyPatch]
internal static class PenitentAbilityExtras
{
    internal const string BeamPrefix = "coop/penitent-beam/";
    private static Material _localBeam;
    private static float _nextBeamUpdate;
    private static Material _beamTemplate;

    private static bool Connected => Main.Multiplayer?.NetworkManager?.IsConnected == true &&
        Main.Multiplayer.CurrentlyInLevel;

    [HarmonyPostfix]
    [HarmonyPatch(typeof(PenitentCancelEffect), nameof(PenitentCancelEffect.PlayCancelEffect))]
    private static void SendCancelFlash(PenitentCancelEffect __instance, MasterShaderEffects ___shaderEffects)
    {
        if (Connected && ___shaderEffects != null && __instance == Core.Logic?.Penitent?.CancelEffect)
            PlayerHitEffects.Send(PlayerHitEffects.CancelFlashEvent);
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(PenitentLightBeamEffect), "PushPlayerColor")]
    private static void StartBeamTint(Penitent ____owner, Material ___penitentBlueTintMaterial)
    {
        if (____owner != Core.Logic?.Penitent)
            return;
        _localBeam = ___penitentBlueTintMaterial;
        _nextBeamUpdate = 0f;
        UpdateLocal();
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(PenitentLightBeamEffect), "PopPlayerColor")]
    private static void StopBeamTint(Penitent ____owner)
    {
        if (____owner != Core.Logic?.Penitent)
            return;
        _localBeam = null;
        if (Connected)
            Main.Multiplayer.NetworkManager.SendPlayerAudio(BeamPrefix + "off");
    }

    internal static void UpdateLocal()
    {
        if (!Connected || _localBeam == null || Time.unscaledTime < _nextBeamUpdate)
            return;
        _nextBeamUpdate = Time.unscaledTime + 0.25f;
        Main.Multiplayer.NetworkManager.SendPlayerAudio(BeamPrefix + "on/" + _localBeam.name);
    }

    internal static void ClearRoom()
    {
        _localBeam = null;
        _beamTemplate = null;
        _nextBeamUpdate = 0f;
    }

    internal static void ReceiveBeam(OtherPlayerScript player, string message)
    {
        if (message == BeamPrefix + "off")
        {
            player.SetBeamTint(null);
            return;
        }
        string prefix = BeamPrefix + "on/";
        if (!message.StartsWith(prefix, StringComparison.Ordinal))
            return;
        string name = message.Substring(prefix.Length);
        if (_beamTemplate == null || _beamTemplate.name != name)
        {
            var field = AccessTools.Field(typeof(PenitentLightBeamEffect), "penitentBlueTintMaterial");
            foreach (var effect in Resources.FindObjectsOfTypeAll<PenitentLightBeamEffect>())
            {
                if (effect != null && field?.GetValue(effect) is Material template &&
                    template != null && template.name == name)
                {
                    _beamTemplate = template;
                    break;
                }
            }
        }
        if (_beamTemplate != null && _beamTemplate.name == name)
            player.SetBeamTint(_beamTemplate);
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(GuiltDropRecover), "PlayBlastFx")]
    private static void SendGuiltRecovery(GuiltDropRecover __instance, string ___EnergyBlastFx)
    {
        if (Connected && __instance.EntityOwner == Core.Logic?.Penitent)
            PenitentNativeOneShot.SendAt(___EnergyBlastFx, __instance.transform.position);
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(GuiltDropCollectibleItem), "PlayVanishGuilt")]
    private static void SendGuiltVanish(GuiltDropCollectibleItem __instance, string ___VanishingGuiltFx)
    {
        if (Connected && Core.Logic?.Penitent != null)
            PenitentNativeOneShot.SendAt(___VanishingGuiltFx, __instance.transform.position);
    }
}

