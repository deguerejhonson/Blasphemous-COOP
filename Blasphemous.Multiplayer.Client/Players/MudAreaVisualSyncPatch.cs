using Framework.Managers;
using Gameplay.GameControllers.Environment.AreaEffects;
using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.Players
{
    [HarmonyPatch]
    internal static class MudAreaVisualSyncPatch
    {
        internal const string EventPrefix = "coop/mud-area/visual/";
        private static readonly FieldInfo EnterVisual = AccessTools.Field(typeof(MudAreaEffect), "vfxOnEnter");
        private static readonly FieldInfo ExitVisual = AccessTools.Field(typeof(MudAreaEffect), "vfxOnExit");
        private static readonly FieldInfo HeightOffset = AccessTools.Field(typeof(MudAreaEffect), "vfxYOffset");

        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(MudAreaEffect), "OnEnterAreaEffect", new[] { typeof(Collider2D) });
            yield return AccessTools.Method(typeof(MudAreaEffect), "OnExitAreaEffect", new[] { typeof(Collider2D) });
        }

        private static void Postfix(MudAreaEffect __instance, Collider2D __0, MethodBase __originalMethod)
        {
            var multiplayer = Main.Multiplayer;
            var local = Core.Logic?.Penitent;
            if (multiplayer?.NetworkManager.IsConnected != true || local == null || __0 == null ||
                __0.GetComponentInParent<Gameplay.GameControllers.Penitent.Penitent>() != local)
                return;

            bool entering = __originalMethod.Name == "OnEnterAreaEffect";
            if (GetVisual(__instance, entering) == null)
                return;

            Vector3 area = __instance.transform.position;
            string data = string.Format(CultureInfo.InvariantCulture, "{0}/{1:R}/{2:R}/{3:R}/{4:R}",
                entering ? "enter" : "exit", area.x, area.y, area.z, __0.transform.position.x);
            multiplayer.PlayerAudioSyncManager.Send(EventPrefix + data);
        }

        internal static void Play(string message)
        {
            string[] parts = message.Substring(EventPrefix.Length).Split('/');
            if (parts.Length != 5 || (parts[0] != "enter" && parts[0] != "exit") ||
                !TryCoordinate(parts[1], out float x) || !TryCoordinate(parts[2], out float y) ||
                !TryCoordinate(parts[3], out float z) || !TryCoordinate(parts[4], out float splashX))
                return;

            bool entering = parts[0] == "enter";
            Vector3 position = new Vector3(x, y, z);
            foreach (var area in UnityEngine.Object.FindObjectsOfType<MudAreaEffect>())
            {
                Vector3 origin = area.transform.position;
                if ((origin - position).sqrMagnitude > 0.0001f)
                    continue;

                GameObject visual = GetVisual(area, entering);
                var pool = PoolManager.Instance;
                if (visual == null || pool == null || !(HeightOffset?.GetValue(area) is float offset))
                    continue;

                pool.ReuseObject(visual, new Vector3(splashX, origin.y + offset, origin.z),
                    Quaternion.identity, false, 1);
                return;
            }
        }

        private static GameObject GetVisual(MudAreaEffect area, bool entering) =>
            (entering ? EnterVisual : ExitVisual)?.GetValue(area) as GameObject;

        private static bool TryCoordinate(string text, out float value) =>
            float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
            !float.IsNaN(value) && !float.IsInfinity(value);
    }
}

