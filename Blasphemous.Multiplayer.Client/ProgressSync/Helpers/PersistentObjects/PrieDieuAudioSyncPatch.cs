using Framework.Managers;
using HarmonyLib;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Tools.Level.Interactables;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.ProgressSync.Helpers.PersistentObjects
{
    [HarmonyPatch]
    internal static class PrieDieuAudioSyncPatch
    {
        private const string Activation = "<ActivationLogic>c__Iterator1";
        private const string Reactivation = "<ReActivationLogic>c__Iterator2";
        internal const string AudioPrefix = "coop/priedieu/";

        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (var iterator in typeof(PrieDieu).GetNestedTypes(BindingFlags.NonPublic))
            {
                if (iterator.Name != Activation && iterator.Name != Reactivation)
                    continue;

                var method = AccessTools.Method(iterator, "MoveNext");
                if (method != null)
                    yield return method;
            }
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var native = AccessTools.Method(typeof(FMODAudioManager), nameof(FMODAudioManager.PlaySfxOnCatalog),
                new[] { typeof(string), typeof(float) });
            var relay = AccessTools.Method(typeof(PrieDieuAudioSyncPatch), nameof(PlayAndRelay));
            foreach (var instruction in instructions)
            {
                if (instruction.opcode == OpCodes.Callvirt && object.Equals(instruction.operand, native))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = relay;
                }
                yield return instruction;
            }
        }

        private static void PlayAndRelay(FMODAudioManager audio, string key, float delay)
        {
            audio.PlaySfxOnCatalog(key, delay);
            var multiplayer = Main.Multiplayer;
            string scene = Core.LevelManager?.currentLevel?.LevelName;
            if (!string.IsNullOrEmpty(key) && !string.IsNullOrEmpty(scene) &&
                multiplayer?.NetworkManager.IsConnected == true)
                Main.Instance.StartCoroutine(RelayAfterDelay(key, delay, scene));
        }

        private static IEnumerator RelayAfterDelay(string key, float delay, string scene)
        {
            yield return new WaitForSeconds(Mathf.Max(0f, delay));
            var multiplayer = Main.Multiplayer;
            if (multiplayer?.NetworkManager.IsConnected == true &&
                multiplayer.CurrentlyInLevel && Core.LevelManager?.currentLevel?.LevelName == scene)
                multiplayer.PlayerAudioSyncManager.Send(AudioPrefix + key);
        }
    }
}
