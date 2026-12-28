using System;
using System.Globalization;
using Blasphemous.Multiplayer.Client.Players;
using Framework.Managers;
using Gameplay.GameControllers.Bosses.CommonAttacks;
using Gameplay.GameControllers.Bosses.PontiffGiant;
using Gameplay.GameControllers.Bosses.PontiffHusk;
using Gameplay.GameControllers.Bosses.PontiffOldman;
using Gameplay.GameControllers.Bosses.Quirce.Attack;
using Gameplay.GameControllers.Entities;
using HarmonyLib;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.BossSync;

internal static class PontiffEffects
{
    private static readonly AccessTools.FieldRef<PontiffOldmanBehaviour, BossAreaSummonAttack>
        OldmanLightning = AccessTools.FieldRefAccess<PontiffOldmanBehaviour, BossAreaSummonAttack>("lightningAttack"),
        OldmanInstant = AccessTools.FieldRefAccess<PontiffOldmanBehaviour, BossAreaSummonAttack>("instantLightningAttack");
    private static readonly AccessTools.FieldRef<PontiffGiantBehaviour, BossAreaSummonAttack>
        GiantLightning = AccessTools.FieldRefAccess<PontiffGiantBehaviour, BossAreaSummonAttack>("lightningAreas"),
        GiantShockwave = AccessTools.FieldRefAccess<PontiffGiantBehaviour, BossAreaSummonAttack>("magicShockwave"),
        GiantBeam = AccessTools.FieldRefAccess<PontiffGiantBehaviour, BossAreaSummonAttack>("beamAttack");
    private static readonly AccessTools.FieldRef<PontiffOldmanBehaviour, BossStraightProjectileAttack>
        OldmanMagic = AccessTools.FieldRefAccess<PontiffOldmanBehaviour, BossStraightProjectileAttack>("magicProjectileLauncher"),
        OldmanToxic = AccessTools.FieldRefAccess<PontiffOldmanBehaviour, BossStraightProjectileAttack>("toxicProjectileLauncher");
    private static readonly AccessTools.FieldRef<PontiffGiantBehaviour, BossStraightProjectileAttack>
        GiantMagic = AccessTools.FieldRefAccess<PontiffGiantBehaviour, BossStraightProjectileAttack>("magicProjectileLauncher"),
        GiantToxic = AccessTools.FieldRefAccess<PontiffGiantBehaviour, BossStraightProjectileAttack>("toxicProjectileLauncher");

    private static bool _playingRemote;
    private static int _creatingArea;

    private static bool IsHost => Main.Multiplayer.SteamSessionManager.IsHost;

    private static BossAreaSummonAttack Area(Enemy boss, int index) => boss switch
    {
        PontiffOldman oldman when oldman.Behaviour != null => index switch
        {
            0 => OldmanLightning(oldman.Behaviour),
            1 => OldmanInstant(oldman.Behaviour),
            _ => null
        },
        PontiffGiant giant when giant.Behaviour != null => index switch
        {
            0 => GiantLightning(giant.Behaviour),
            1 => GiantShockwave(giant.Behaviour),
            2 => GiantBeam(giant.Behaviour),
            _ => null
        },
        PontiffHuskBoss sentinel when sentinel.Behaviour != null && index == 0 => sentinel.Behaviour.ChargedBlastAttack,
        _ => null
    };

    private static GameObject Prefab(Enemy boss, int index) => boss switch
    {
        PontiffOldman oldman when oldman.Behaviour != null => index switch
        {
            0 => oldman.Behaviour.fireSignPrefab,
            1 => oldman.Behaviour.lightningSignPrefab,
            2 => oldman.Behaviour.toxicSignPrefab,
            3 => oldman.Behaviour.magicSignPrefab,
            _ => null
        },
        PontiffGiant giant when giant.Behaviour != null => index switch
        {
            0 => giant.Behaviour.fireSignPrefab,
            1 => giant.Behaviour.lightningSignPrefab,
            2 => giant.Behaviour.toxicSignPrefab,
            3 => giant.Behaviour.magicSignPrefab,
            4 => giant.Behaviour.deathExplosionPrefab,
            5 => giant.Behaviour.swordMagicPrefab,
            _ => null
        },
        PontiffHuskBoss sentinel when sentinel.Behaviour != null && index == 0 => sentinel.Behaviour.ChargedBlastExplosion,
        _ => null
    };

    internal static Enemy AttackOwner(Component source)
    {
        var boss = PontiffSync.FindFight()?.Boss;
        if (source is BossAreaSummonAttack)
        {
            for (int index = 0; index < 3; index++)
                if (Area(boss, index) == source)
                    return boss;
        }
        else if (source is BossStraightProjectileAttack)
        {
            switch (boss)
            {
                case PontiffOldman oldman when oldman.Behaviour != null:
                    if (source == OldmanMagic(oldman.Behaviour) || source == OldmanToxic(oldman.Behaviour))
                        return oldman;
                    break;
                case PontiffGiant giant when giant.Behaviour != null:
                    if (source == GiantMagic(giant.Behaviour) || source == GiantToxic(giant.Behaviour))
                        return giant;
                    break;
                case PontiffHuskBoss sentinel when sentinel.Behaviour != null && source == sentinel.Behaviour.AccProjectileAttack:
                    return sentinel;
            }
        }
        return null;
    }

    internal static Enemy AreaOwner(GameObject source)
    {
        var replica = source != null ? source.GetComponentInParent<PontiffSpawnedEffect>() : null;
        return replica != null && replica.isActiveAndEnabled ? replica.Owner : null;
    }

    [HarmonyPatch(typeof(BossAreaSummonAttack), "InstantiateArea")]
    private static class SummonedArea
    {
        private static void Prefix() => _creatingArea++;

        private static void Postfix(BossAreaSummonAttack __instance, GameObject __0, float __3, GameObject __result)
        {
            if (__result == null || _playingRemote || AttackOwner(__instance) is not Enemy boss)
                return;
            int index = 0;
            while (index < 3 && Area(boss, index) != __instance)
                index++;
            bool defaultPrefab = __0 == __instance.areaPrefab;
            int variant = defaultPrefab ? -1 : __instance.areaPrefabs?.IndexOf(__0) ?? -1;
            if ((!defaultPrefab && variant < 0) || index == 3)
                return;
            Mark(__result, boss, hide: !IsHost, blockDamage: !IsHost);
            if (!IsHost)
                return;

            var renderer = __result.GetComponentInChildren<SpriteRenderer>();
            string prefix = string.Format(CultureInfo.InvariantCulture, "area/{0}/{1}/{2:R}/{3}/",
                index, variant, __3, renderer != null && renderer.flipX ? 1 : 0);
            Send(prefix + Pose(__result.transform));
        }

        private static void Finalizer() => _creatingArea--;
    }

    [HarmonyPatch(typeof(PoolManager), nameof(PoolManager.ReuseObject),
        new[] { typeof(GameObject), typeof(Vector3), typeof(Quaternion), typeof(bool), typeof(int) })]
    private static class PooledEffect
    {
        private static void Postfix(GameObject __0, PoolManager.ObjectInstance __result)
        {
            if (__0 == null || __result == null || _playingRemote || _creatingArea != 0 || !PontiffSync.InCoop ||
                PontiffSync.FindFight()?.Boss is not Enemy boss)
                return;
            int index = 0;
            while (index < 6 && Prefab(boss, index) != __0)
                index++;
            if (index == 6 || __result.GameObject == null)
                return;

            Mark(__result.GameObject, boss, hide: !IsHost, blockDamage: !IsHost);
            if (IsHost)
                Send("fx/" + index.ToString(CultureInfo.InvariantCulture) + "/" + Pose(__result.GameObject.transform));
        }
    }

    [HarmonyPatch(typeof(BossSpawnedAreaAttack), nameof(BossSpawnedAreaAttack.Attack))]
    private static class AreaDamage
    {
        private static bool Prefix(BossSpawnedAreaAttack __instance)
        {
            if (!PontiffSync.InCoop || IsHost)
                return true;
            var effect = __instance.GetComponentInParent<PontiffSpawnedEffect>();
            return effect == null || !effect.isActiveAndEnabled || !effect.BlockDamage;
        }
    }

    private static void Mark(GameObject effect, Enemy boss, bool hide, bool blockDamage)
    {
        var marker = effect.GetComponent<PontiffSpawnedEffect>() ?? effect.AddComponent<PontiffSpawnedEffect>();
        marker.Set(boss, hide, blockDamage);
    }

    private static void Send(string payload) => Main.Multiplayer.NetworkManager.SendPlayerAudio(PontiffSync.EffectPrefix + payload);

    private static string Pose(Transform transform)
    {
        Vector3 point = transform.position;
        return string.Format(CultureInfo.InvariantCulture, "{0:R}/{1:R}/{2:R}/{3:R}", point.x, point.y, point.z,
            transform.eulerAngles.z);
    }

    private static bool ReadPose(string[] fields, int index, out Vector3 point, out float angle)
    {
        point = default;
        angle = 0f;
        return InteractableSoundSync.TryNumber(fields[index], out point.x) &&
            InteractableSoundSync.TryNumber(fields[index + 1], out point.y) &&
            InteractableSoundSync.TryNumber(fields[index + 2], out point.z) &&
            InteractableSoundSync.TryNumber(fields[index + 3], out angle);
    }

    internal static void Receive(string message)
    {
        if (!PontiffSync.InCoop || IsHost || !message.StartsWith(PontiffSync.EffectPrefix, StringComparison.Ordinal) ||
            PontiffSync.FindFight()?.Boss is not Enemy boss)
            return;
        string[] fields = message.Substring(PontiffSync.EffectPrefix.Length).Split('/');
        if (fields.Length < 2 || !int.TryParse(fields[1], out int index))
            return;

        _playingRemote = true;
        try
        {
            if (fields[0] == "area" && fields.Length == 9 && Area(boss, index) is BossAreaSummonAttack attack &&
                attack != null && int.TryParse(fields[2], out int variant) &&
                InteractableSoundSync.TryNumber(fields[3], out float strength) &&
                ReadPose(fields, 5, out var point, out float angle))
            {
                GameObject effect;
                if (variant == -1 && attack.areaPrefab != null)
                    effect = attack.SummonAreaOnPoint(point, angle, strength, null);
                else if (variant >= 0 && attack.areaPrefabs != null && variant < attack.areaPrefabs.Count)
                    effect = attack.SummonAreaOnPoint(variant, point, angle, strength, null);
                else
                    return;
                if (effect == null)
                    return;

                // The spawning prefab can snap itself to the floor. Match the host's final origin.
                effect.transform.SetPositionAndRotation(point, Quaternion.Euler(0f, 0f, angle));
                if (effect.GetComponentInChildren<SpriteRenderer>() is SpriteRenderer renderer && renderer != null)
                    renderer.flipX = fields[4] == "1";
                if (boss is PontiffHuskBoss sentinel)
                    effect.transform.SetParent(sentinel.Behaviour.combatAreaParent, true);
                Mark(effect, boss, hide: false, blockDamage: true);
            }
            else if (fields[0] == "fx" && fields.Length == 6 && Prefab(boss, index) is GameObject prefab &&
                prefab != null && ReadPose(fields, 2, out var fxPoint, out float fxAngle))
            {
                var effect = PoolManager.Instance.ReuseObject(prefab, fxPoint, Quaternion.Euler(0f, 0f, fxAngle));
                if (effect?.GameObject == null)
                    return;
                Mark(effect.GameObject, boss, hide: false, blockDamage: true);
            }
        }
        finally
        {
            _playingRemote = false;
        }
    }
}

internal sealed class PontiffSpawnedEffect : MonoBehaviour
{
    private PooledEffectVisibility _visibility;
    internal Enemy Owner { get; private set; }
    internal bool BlockDamage { get; private set; }

    internal void Set(Enemy owner, bool hide, bool blockDamage)
    {
        Restore();
        Owner = owner;
        BlockDamage = blockDamage;
        if (!hide)
            return;
        _visibility.Capture(gameObject);
        LateUpdate();
    }

    private void LateUpdate()
    {
        if (!_visibility.IsCaptured)
            return;
        if (!PontiffSync.InCoop)
        {
            Restore();
            return;
        }
        _visibility.Hide();
    }

    private void OnDisable() => Restore();

    private void Restore()
    {
        _visibility.Restore();
        Owner = null;
        BlockDamage = false;
    }
}
