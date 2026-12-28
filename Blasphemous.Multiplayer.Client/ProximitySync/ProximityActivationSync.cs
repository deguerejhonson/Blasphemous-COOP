using Blasphemous.Multiplayer.Client.Players;
using Blasphemous.Multiplayer.Client;
using Blasphemous.ModdingAPI;
using Framework.Managers;
using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Blasphemous.Multiplayer.Client.ProximitySync
{
    public sealed class ProximityActivationSyncManager
    {
        private bool _applyingRemoteActivation;

        public bool Intercept(Component source, Collider2D collision, string methodName)
        {
            Multiplayer multiplayer = Main.Multiplayer;
            if (_applyingRemoteActivation || multiplayer == null || !multiplayer.NetworkManager.IsConnected ||
                source == null || collision == null || !IsPlayerCollider(collision))
                return true;

            if (multiplayer.SteamSessionManager.IsHost)
            {
                string triggerId = MakeTriggerId(source, methodName);
                if (!string.IsNullOrEmpty(triggerId))
                    multiplayer.NetworkManager.SendProximityActivation(GetSceneName(), triggerId);
                return true;
            }

            if (IsLocalPlayerCollider(collision))
            {
                string triggerId = MakeTriggerId(source, methodName);
                if (!string.IsNullOrEmpty(triggerId))
                    multiplayer.NetworkManager.SendProximityActivation(GetSceneName(), triggerId);
            }

            // Guests wait for the authoritative trigger signal. This covers
            // their own proximity and any host proxy trigger received locally.
            return false;
        }

        public void Receive(string playerName, string scene, string triggerId)
        {
            if (scene != GetSceneName() || string.IsNullOrEmpty(triggerId) || Core.Logic?.Penitent == null)
                return;

            if (!TryResolveTrigger(triggerId, out Component component, out MethodInfo method))
            {
                ModLog.Warn($"Could not find proximity activation '{triggerId}' in {scene}, requested by {playerName}");
                return;
            }

            Collider2D playerCollider = FindLocalPlayerCollider();
            if (playerCollider == null)
            {
                ModLog.Warn($"Could not find local player collider for proximity activation '{triggerId}'");
                return;
            }

            try
            {
                _applyingRemoteActivation = true;
                method.Invoke(component, new object[] { playerCollider });
                ModLog.Info($"Applied proximity activation '{triggerId}' from {playerName}");
            }
            catch (Exception exception)
            {
                ModLog.Error($"Failed to apply proximity activation '{triggerId}': {exception.Message}");
            }
            finally
            {
                _applyingRemoteActivation = false;
            }
        }

        private static bool IsPlayerCollider(Collider2D collision)
        {
            return IsLocalPlayerCollider(collision) || collision.GetComponentInParent<OtherPlayerScript>() != null;
        }

        private static bool IsLocalPlayerCollider(Collider2D collision)
        {
            Transform localPlayer = Core.Logic?.Penitent != null ? Core.Logic.Penitent.transform : null;
            return localPlayer != null && (collision.transform == localPlayer || collision.transform.IsChildOf(localPlayer));
        }

        private static Collider2D FindLocalPlayerCollider()
        {
            Collider2D[] colliders = Core.Logic.Penitent.GetComponentsInChildren<Collider2D>(true);
            foreach (Collider2D collider in colliders)
            {
                if (collider != null && collider.enabled && !collider.isTrigger)
                    return collider;
            }
            return null;
        }

        private static string MakeTriggerId(Component component, string methodName)
        {
            if (component == null || !component.gameObject.scene.IsValid())
                return string.Empty;

            GameObject[] roots = component.gameObject.scene.GetRootGameObjects();
            Transform current = component.transform;
            List<int> childPath = new();
            while (current.parent != null)
            {
                childPath.Add(current.GetSiblingIndex());
                current = current.parent;
            }

            int rootIndex = Array.IndexOf(roots, current.gameObject);
            if (rootIndex < 0)
                return string.Empty;

            childPath.Reverse();
            string path = rootIndex.ToString();
            foreach (int childIndex in childPath)
                path += "/" + childIndex;

            return component.GetType().FullName + "|" + methodName + "|" + path;
        }

        private static bool TryResolveTrigger(string triggerId, out Component component, out MethodInfo method)
        {
            component = null;
            method = null;
            string[] parts = triggerId.Split(new[] { '|' }, 3);
            if (parts.Length != 3)
                return false;

            string[] indices = parts[2].Split('/');
            if (indices.Length == 0 || !int.TryParse(indices[0], out int rootIndex))
                return false;

            GameObject[] roots = SceneManager.GetActiveScene().GetRootGameObjects();
            if (rootIndex < 0 || rootIndex >= roots.Length)
                return false;

            Transform target = roots[rootIndex].transform;
            for (int i = 1; i < indices.Length; i++)
            {
                if (!int.TryParse(indices[i], out int childIndex) || childIndex < 0 || childIndex >= target.childCount)
                    return false;
                target = target.GetChild(childIndex);
            }

            foreach (Component candidate in target.GetComponents<Component>())
            {
                if (candidate == null || candidate.GetType().FullName != parts[0])
                    continue;

                MethodInfo candidateMethod = AccessTools.Method(candidate.GetType(), parts[1], new[] { typeof(Collider2D) });
                if (candidateMethod != null)
                {
                    component = candidate;
                    method = candidateMethod;
                    return true;
                }
            }
            return false;
        }

        private static string GetSceneName() => Core.LevelManager?.currentLevel?.LevelName ?? string.Empty;
    }

    [HarmonyPatch]
    internal static class ProximityActivationPatch
    {
        private static readonly string[] TriggerTypes =
        {
            "TimelineLauncherTrigger",
            "PontiffHuskiesCombatTrigger",
            "Gameplay.GameControllers.Environment.Traps.GhostTrap.GhostTriggerTrap",
            "Tools.Level.Actionables.TriggerBasedTrap"
        };

        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (string typeName in TriggerTypes)
            {
                Type type = AccessTools.TypeByName(typeName);
                MethodInfo method = type != null
                    ? AccessTools.Method(type, "OnTriggerEnter2D", new[] { typeof(Collider2D) })
                    : null;
                if (method != null)
                    yield return method;
            }
        }

        private static bool Prefix(Component __instance, Collider2D __0, MethodBase __originalMethod)
        {
            return Main.Multiplayer?.ProximityActivationSyncManager?.Intercept(
                __instance, __0, __originalMethod.Name) ?? true;
        }
    }
}
