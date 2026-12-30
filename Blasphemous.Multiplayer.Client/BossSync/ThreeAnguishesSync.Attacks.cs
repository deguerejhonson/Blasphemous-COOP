using System.Collections.Generic;
using System.Globalization;
using Blasphemous.Multiplayer.Client.Players;
using Blasphemous.Multiplayer.Common;
using Framework.Managers;
using Framework.Pooling;
using Gameplay.GameControllers.Bosses.Quirce.Attack;
using Gameplay.GameControllers.Bosses.TresAngustias;
using HarmonyLib;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.BossSync;

internal static partial class ThreeAnguishesSync
{
    private struct AreaVisual
    {
        internal GameObject Effect;
        internal int Variant;
    }

    private static readonly List<AreaVisual> AreaVisuals = new();
    private static readonly HashSet<BossSpawnedAreaAttack> ReplicaAreas = new();
    private static readonly Queue<string[]> PendingAttackVisuals = new();
    private static List<TileableBeamLauncher> _spearSegments;
    private static bool _replayingArea;

    private static BossInstantProjectileAttack SpearAttack(int index)
    {
        var behaviour = _master != null ? _master.Behaviour : null;
        if (behaviour == null)
            return null;
        var actor = index switch
        {
            0 => behaviour.singleAnguishLance,
            1 => behaviour.singleAnguishShield,
            _ => null
        };
        return actor != null ? actor.Behaviour?.spearAttack : null;
    }

    private static int SpearIndex(BossInstantProjectileAttack attack)
    {
        for (int index = 0; index < 2; index++)
            if (SpearAttack(index) == attack)
                return index;
        return -1;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(BossAreaSummonAttack), "InstantiateArea")]
    private static void TrackArea(BossAreaSummonAttack __instance, GameObject __0, GameObject __result)
    {
        if (_master == null || __instance != _master.Behaviour?.bossAreaAttack || __result == null || _replayingArea)
            return;
        if (IsReceiver)
        {
            // A local action may already have been queued when the first host pose arrived.
            __result.SetActive(false);
            return;
        }
        if (!IsAuthority(_master))
            return;
        bool defaultPrefab = __0 == __instance.areaPrefab;
        int variant = defaultPrefab ? -1 : __instance.areaPrefabs?.IndexOf(__0) ?? -1;
        if (defaultPrefab || variant >= 0)
            AreaVisuals.Add(new AreaVisual { Effect = __result, Variant = variant });
        else
            TrackEffect(_master, __result, __0);
    }

    private static void SendAreaVisuals(TresAngustiasMaster master)
    {
        foreach (var visual in AreaVisuals)
        {
            if (visual.Effect == null || !visual.Effect.activeInHierarchy)
                continue;
            // LaunchAction can still reparent and reposition the area after InstantiateArea returns.
            var node = visual.Effect.transform;
            bool attached = node.parent == master.Behaviour.transform;
            var renderer = visual.Effect.GetComponent<BossSpawnedAreaAttack>()?.SpriteRenderer;
            var tint = renderer != null ? renderer.color : Color.white;
            int flags = (attached ? 1 : 0) | (renderer != null && renderer.flipX ? 2 : 0);
            SendAttackVisual(string.Format(CultureInfo.InvariantCulture, "area/{0}/{1}/{2}/",
                visual.Variant, flags, ColorUtility.ToHtmlStringRGBA(tint)) + EncodeAttackPose(node, attached));
        }
        AreaVisuals.Clear();
    }

    [HarmonyPrefix, HarmonyPatch(typeof(BossSpawnedAreaAttack), nameof(BossSpawnedAreaAttack.Attack))]
    private static bool DamageFromArea(BossSpawnedAreaAttack __instance) =>
        !IsReceiver || !ReplicaAreas.Contains(__instance);

    [HarmonyPatch(typeof(BossInstantProjectileAttack), nameof(BossInstantProjectileAttack.Shoot),
        new[] { typeof(Vector2), typeof(Vector2) })]
    private static class SpearVisuals
    {
        private static bool Prefix(BossInstantProjectileAttack __instance,
            ref List<GameObject> __result, out List<TileableBeamLauncher> __state)
        {
            __state = _spearSegments;
            _spearSegments = null;
            if (SpearIndex(__instance) < 0)
                return true;
            if (IsReceiver)
            {
                __result = new List<GameObject>();
                return false;
            }
            if (IsAuthority(_master))
                _spearSegments = new List<TileableBeamLauncher>();
            return true;
        }

        private static void Postfix(BossInstantProjectileAttack __instance)
        {
            if (_spearSegments == null)
                return;
            string prefix = "line/" + SpearIndex(__instance).ToString(CultureInfo.InvariantCulture) + "/";
            foreach (var segment in _spearSegments)
                if (segment != null && segment.maxRange > 0f)
                    SendAttackVisual(prefix + segment.maxRange.ToString("R", CultureInfo.InvariantCulture) + "/" +
                        EncodeAttackPose(segment.transform));
        }

        private static void Finalizer(List<TileableBeamLauncher> __state) => _spearSegments = __state;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(TileableBeamLauncher), nameof(TileableBeamLauncher.TriggerBeamBodyAnim))]
    private static void TrackSpearSegment(TileableBeamLauncher __instance) => _spearSegments?.Add(__instance);

    [HarmonyPostfix, HarmonyPatch(typeof(BossInstantProjectileAttack), "InstantiateObject")]
    private static void TrackSpear(BossInstantProjectileAttack __instance, DashAttackInstantiations __0, GameObject __result)
    {
        if (__result == null || _spearSegments == null)
            return;
        int actor = SpearIndex(__instance);
        if (actor < 0)
            return;
        int index = __instance.objectsToInstantiate?.IndexOf(__0) ?? -1;
        if (index >= 0)
            SendAttackVisual(string.Format(CultureInfo.InvariantCulture, "piece/{0}/{1}/", actor, index) +
                EncodeAttackPose(__result.transform));
        else
            TrackEffect(_master, __result, __0.prefabToInstantiate);
    }

    private static void SendAttackVisual(string payload) =>
        BossPlayback.SendRoomEffect(Protocol.ThreeAnguishesAttackMessage + "/" + payload);

    private static string EncodeAttackPose(Transform transform, bool local = false)
    {
        var point = local ? transform.localPosition : transform.position;
        var angles = local ? transform.localEulerAngles : transform.eulerAngles;
        return string.Format(CultureInfo.InvariantCulture, "{0:R}/{1:R}/{2:R}/{3:R}", point.x, point.y, point.z, angles.z);
    }

    private static bool ReadAttackPose(string[] parts, int index, out Vector3 point, out float angle)
    {
        point = default;
        angle = 0f;
        return InteractableSoundSync.TryNumber(parts[index], out point.x) &&
            InteractableSoundSync.TryNumber(parts[index + 1], out point.y) &&
            InteractableSoundSync.TryNumber(parts[index + 2], out point.z) &&
            InteractableSoundSync.TryNumber(parts[index + 3], out angle);
    }

    private static void PlayAttackVisual(TresAngustiasMaster master, string[] parts)
    {
        if (parts[2] == "area")
        {
            PlayAreaVisual(master.Behaviour, parts);
            return;
        }
        if (!int.TryParse(parts[3], out int actor))
            return;
        var spear = SpearAttack(actor);
        if (spear == null || !ReadAttackPose(parts, 5, out var point, out float angle))
            return;
        var rotation = Quaternion.Euler(0f, 0f, angle);
        if (parts[2] == "line")
        {
            if (InteractableSoundSync.TryNumber(parts[4], out float length))
                BossNativeAttackEffects.ReplayNativeBeam(spear, point, rotation, length);
        }
        else if (int.TryParse(parts[4], out int index) && index >= 0 &&
            spear.objectsToInstantiate != null && index < spear.objectsToInstantiate.Count)
        {
            var prefab = spear.objectsToInstantiate[index].prefabToInstantiate;
            if (prefab == null)
                return;
            if (prefab.GetComponent<PoolObject>() != null)
                PoolManager.Instance.ReuseObject(prefab, point, rotation, true, spear.itemsPoolSize);
            else
                UnityEngine.Object.Instantiate(prefab, point, rotation);
        }
    }

    private static void PlayAreaVisual(TresAngustiasMasterBehaviour behaviour, string[] parts)
    {
        var area = behaviour.bossAreaAttack;
        if (area == null || !int.TryParse(parts[3], out int variant) ||
            !byte.TryParse(parts[4], out byte flags) || flags > 3 ||
            !ColorUtility.TryParseHtmlString("#" + parts[5], out var tint) ||
            !ReadAttackPose(parts, 6, out var point, out float angle))
            return;
        bool attached = (flags & 1) != 0;
        var anchor = behaviour.transform;
        var worldPoint = attached ? anchor.TransformPoint(point) : point;
        float worldAngle = attached ? anchor.eulerAngles.z + angle : angle;
        GameObject effect;
        _replayingArea = true;
        try
        {
            if (variant == -1 && area.areaPrefab != null)
                effect = area.SummonAreaOnPoint(worldPoint, worldAngle, 1f, null);
            else if (variant >= 0 && area.areaPrefabs != null && variant < area.areaPrefabs.Count)
                effect = area.SummonAreaOnPoint(variant, worldPoint, worldAngle, 1f, null);
            else
                return;
        }
        finally { _replayingArea = false; }
        if (effect == null)
            return;
        if (attached || effect.transform.parent == anchor)
            effect.transform.SetParent(attached ? anchor : null, true);
        effect.transform.SetPositionAndRotation(worldPoint, Quaternion.Euler(0f, 0f, worldAngle));
        var replica = effect.GetComponent<BossSpawnedAreaAttack>();
        if (replica == null)
            return;
        ReplicaAreas.Add(replica);
        if (replica.SpriteRenderer != null)
        {
            replica.SpriteRenderer.color = tint;
            replica.SpriteRenderer.flipX = (flags & 2) != 0;
        }
    }

    private static void ClearAttackVisuals()
    {
        foreach (var replica in ReplicaAreas)
            if (replica != null && replica.gameObject.activeSelf)
                replica.gameObject.SetActive(false);
        ReplicaAreas.Clear();
        AreaVisuals.Clear();
        PendingAttackVisuals.Clear();
    }
}
