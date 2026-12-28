using Gameplay.GameControllers.Bosses.BossFight;
using Gameplay.GameControllers.Bosses;
using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.BossSync
{
    // Bosses use different entry points for their proximity-driven intros.
    // Patch only the known, parameterless intro starters; later intro steps,
    // attacks, and AI methods must remain local and active.
    [HarmonyPatch]
    internal static class BossIntroSyncPatch
    {
        private static int _nativeIntroDepth;

        private static readonly HashSet<string> IntroStarterNames = new()
        {
            "StartIntro",
            "StartIntroSequence",
            "StartReduxIntroSequence",
            "InitIntro",
            "LaunchIntro",
            "LaunchIntroAction"
        };

        private static IEnumerable<MethodBase> TargetMethods()
        {
            Type[] types;
            try
            {
                types = typeof(BossFightManager).Assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException exception)
            {
                types = exception.Types;
            }

            foreach (Type type in types)
            {
                if (!IsBossIntroType(type))
                    continue;

                foreach (MethodInfo method in type.GetMethods(BindingFlags.Instance | BindingFlags.Public |
                    BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (IntroStarterNames.Contains(method.Name) && method.ReturnType == typeof(void) &&
                        method.GetParameters().Length == 0)
                        yield return method;
                }
            }
        }

        internal static bool IsNativeStarter(Type type, string methodName) =>
            IsBossIntroType(type) && IntroStarterNames.Contains(methodName);

        private static bool IsBossIntroType(Type type) =>
            type != null && typeof(Component).IsAssignableFrom(type) && type != typeof(BossPlayerAwareness) &&
            (type.Namespace?.StartsWith("Gameplay.GameControllers.Bosses.", StringComparison.Ordinal) == true ||
             type.FullName == "AmanecidasFightSpawner" || type.FullName == "AmanecidaArena" ||
             type.FullName == "LaudesArena") &&
            type.FullName != "Gameplay.GameControllers.Bosses.TresAngustias.SingleAnguishBehaviour";

        private static bool Prefix(MethodBase __originalMethod, Component __instance, out bool __state)
        {
            __state = false;
            var multiplayer = Main.Multiplayer;
            if (__instance == null || multiplayer?.NetworkManager.IsConnected != true || _nativeIntroDepth > 0)
                return true;

            if (PontiffSync.InterceptGiantIntro(__instance))
                return PontiffSync.MayStartGiantIntro;

            string triggerId = __instance.GetType().FullName + "|" + __originalMethod.Name;
            var sync = multiplayer.BossSyncManager;
            if (!sync.InterceptBossIntro(__instance, triggerId))
                return false;

            if (sync.FindChoreographyIntro(__instance) != null)
            {
                _nativeIntroDepth++;
                __state = true;
            }
            return true;
        }

        private static void Finalizer(bool __state)
        {
            if (__state)
                _nativeIntroDepth--;
        }
    }
}
