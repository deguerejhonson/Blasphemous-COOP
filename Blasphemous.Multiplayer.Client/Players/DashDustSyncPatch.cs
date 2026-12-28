using Blasphemous.ModdingAPI;
using Framework.Managers;
using Gameplay.GameControllers.Effects.Player.Dash;
using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.Players
{
    [HarmonyPatch]
    internal static class DashDustSyncPatch
    {
        internal const string EventPrefix = "coop/dash/dust/";
        private static readonly FieldInfo StartPrefab =
            AccessTools.Field(typeof(DashDustGenerator), "startDashDustPrefab");
        private static readonly FieldInfo StopPrefab =
            AccessTools.Field(typeof(DashDustGenerator), "stopDashDustPrefab");

        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(DashDustGenerator), "GetStartDashDust", Type.EmptyTypes);
            yield return AccessTools.Method(typeof(DashDustGenerator), "GetStopDashDust", Type.EmptyTypes);
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions,
            MethodBase __originalMethod)
        {
            var native = AccessTools.Method(typeof(PoolManager), nameof(PoolManager.ReuseObject),
                new[] { typeof(GameObject), typeof(Vector3), typeof(Quaternion), typeof(bool), typeof(int) });
            var relay = AccessTools.Method(typeof(DashDustSyncPatch), nameof(SpawnAndRelay));
            bool start = __originalMethod.Name == "GetStartDashDust";
            foreach (var instruction in instructions)
            {
                if (instruction.opcode == OpCodes.Callvirt && object.Equals(instruction.operand, native))
                {
                    var loadGenerator = new CodeInstruction(OpCodes.Ldarg_0);
                    loadGenerator.labels.AddRange(instruction.labels);
                    loadGenerator.blocks.AddRange(instruction.blocks);
                    instruction.labels.Clear();
                    instruction.blocks.Clear();
                    yield return loadGenerator;
                    yield return new CodeInstruction(start ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = relay;
                }
                yield return instruction;
            }
        }

        private static PoolManager.ObjectInstance SpawnAndRelay(PoolManager pool, GameObject prefab,
            Vector3 position, Quaternion rotation, bool createPool, int poolSize,
            DashDustGenerator generator, bool start)
        {
            var dust = pool.ReuseObject(prefab, position, rotation, createPool, poolSize);
            var multiplayer = Main.Multiplayer;
            if (multiplayer?.NetworkManager.IsConnected != true ||
                Core.Logic?.Penitent?.DashDustGenerator != generator)
                return dust;

            try
            {
                var spawned = dust.GameObject;
                var sprite = spawned != null ? spawned.GetComponentInChildren<SpriteRenderer>() : null;
                if (sprite != null)
                {
                    Vector3 point = spawned.transform.position;
                    string payload = string.Format(CultureInfo.InvariantCulture, "{0}/{1:R}/{2:R}/{3:R}/{4}",
                        start ? "start" : "stop", point.x, point.y, point.z, sprite.flipX ? "1" : "0");
                    multiplayer.PlayerAudioSyncManager.Send(EventPrefix + payload);
                }
            }
            catch (Exception exception)
            {
                ModLog.Warn($"[CoopDashDust] Could not relay dust: {exception.Message}");
            }

            return dust;
        }

        internal static void Play(string message)
        {
            string[] parts = message.Substring(EventPrefix.Length).Split('/');
            if (parts.Length != 5 || (parts[0] != "start" && parts[0] != "stop") ||
                (parts[4] != "0" && parts[4] != "1") ||
                !TryCoordinate(parts[1], out float x) ||
                !TryCoordinate(parts[2], out float y) ||
                !TryCoordinate(parts[3], out float z))
                return;

            var generator = Core.Logic?.Penitent?.DashDustGenerator;
            var pool = PoolManager.Instance;
            if (generator == null || pool == null)
                return;

            var field = parts[0] == "start" ? StartPrefab : StopPrefab;
            var prefab = field?.GetValue(generator) as GameObject;
            if (prefab == null)
                return;

            // The native pool calls OnObjectReuse, which initializes SimpleVFX's lifetime.
            var dust = pool.ReuseObject(prefab, new Vector3(x, y, z), Quaternion.identity, true, 4).GameObject;
            var sprite = dust != null ? dust.GetComponentInChildren<SpriteRenderer>() : null;
            if (sprite != null)
                sprite.flipX = parts[4] == "1";
        }

        private static bool TryCoordinate(string value, out float coordinate) =>
            float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out coordinate) &&
            !float.IsNaN(coordinate) && !float.IsInfinity(coordinate);
    }
}
