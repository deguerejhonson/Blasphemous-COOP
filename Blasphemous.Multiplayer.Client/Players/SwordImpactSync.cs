using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using Blasphemous.Multiplayer.Client.Audio;
using Blasphemous.Multiplayer.Client.Players;
using FMOD.Studio;
using Framework.FrameworkCore;
using Framework.Managers;
using Gameplay.GameControllers.Effects.Player.Sparks;
using Gameplay.GameControllers.Entities;
using Gameplay.GameControllers.Entities.Weapon;
using Gameplay.GameControllers.Penitent.Attack;
using HarmonyLib;
using Tools.Level.Actionables;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client;

internal static class SwordImpactSync
{
    internal const string Prefix = "coop/sword-impact/";
    internal const string DamageSuffix = ":sword";
    private static readonly AccessTools.FieldRef<PenitentSword, BloodSpawner> BloodPool =
        AccessTools.FieldRefAccess<PenitentSword, BloodSpawner>("_bloodSpawner");
    private static readonly Action<PenitentSword, Vector3, Hit, EntityOrientation> SpawnSingleBlood =
        AccessTools.MethodDelegate<Action<PenitentSword, Vector3, Hit, EntityOrientation>>(
            AccessTools.DeclaredMethod(typeof(PenitentSword), "SpawnSingleBloodFX"));

    private static PenitentSword _swing;
    private static bool _captureSpark;
    private static BloodCapture _blood;
    private static BloodVFXTable _replayBloodTable;
    private static int _replayBloodIndex;
    private static string _lastImpactRoom;
    private static Vector3 _lastImpact;
    private static float _lastImpactAt = float.NegativeInfinity;

    private sealed class BloodCapture
    {
        internal BloodVFXTable Table;
        internal int Variant = -1;
        internal GameObject Effect;
    }

    private static string Room => Core.LevelManager?.currentLevel?.LevelName;
    private static bool Active => EnemySync.CanShareAudio;
    private static PenitentSword LocalSword => Core.Logic?.Penitent?.PenitentAttack?.CurrentPenitentWeapon as PenitentSword;
    internal static bool IsSwordAttack => _swing != null;
    internal static Vector3? AudioPoint { get; set; }

    private static bool CanCapture(PenitentSword sword) =>
        Active && sword != null && sword == LocalSword &&
        Main.Multiplayer.BossSyncManager?.IsApplyingRemoteDamage != true;

    internal static Vector3 WeaponAudioPoint(Vector3 fallback) =>
        _lastImpactRoom == Room && Time.unscaledTime - _lastImpactAt <= 0.5f ? _lastImpact : fallback;

    internal static Vector3 ImpactPoint(Component target)
    {
        if (target is Entity entity && entity.EntityDamageArea?.DamageAreaCollider is Collider2D body &&
            body != null && body.isActiveAndEnabled)
            return body.bounds.center;
        var collider = target.GetComponentInChildren<Collider2D>();
        return collider != null && collider.isActiveAndEnabled ? collider.bounds.center : target.transform.position;
    }

    private static void RememberImpact(Vector3 point)
    {
        _lastImpactRoom = Room;
        _lastImpactAt = Time.unscaledTime;
        _lastImpact = point;
    }

    [HarmonyPatch(typeof(PenitentSword), nameof(PenitentSword.Attack), new[] { typeof(Hit) })]
    private static class Swing
    {
        private static void Prefix(PenitentSword __instance, out PenitentSword __state)
        {
            __state = _swing;
            _swing = CanCapture(__instance) ? __instance : null;
            if (_swing != null)
                _lastImpactAt = float.NegativeInfinity;
        }

        private static void Finalizer(PenitentSword __state) => _swing = __state;
    }

    [HarmonyPatch(typeof(Weapon), "AttackDamageableEntities")]
    private static class NativeContact
    {
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var damage = AccessTools.DeclaredMethod(typeof(IDamageable), nameof(IDamageable.Damage));
            var apply = AccessTools.DeclaredMethod(typeof(NativeContact), nameof(Apply));
            foreach (var instruction in instructions)
            {
                if (instruction.Calls(damage))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = apply;
                }
                yield return instruction;
            }
        }

        private static void Apply(IDamageable target, Hit hit)
        {
            // The sword captures its sparks independently. Break sounds use the object's native world audio.
            if (!IsSwordAttack || target is not Component component || component == null ||
                component is BreakableObject or PersistentBreakableObject)
            {
                target.Damage(hit);
                return;
            }

            var previous = AudioPoint;
            AudioPoint = ImpactPoint(component);
            RememberImpact(AudioPoint.Value);
            try { target.Damage(hit); }
            finally { AudioPoint = previous; }
        }
    }

    [HarmonyPatch]
    private static class NativeSpark
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(PenitentSword), "GetSwordSparks", new[] { typeof(Vector2) });
            yield return AccessTools.DeclaredMethod(typeof(PenitentSword), nameof(PenitentSword.SpawnSparks));
        }

        private static void Prefix(PenitentSword __instance, out bool __state)
        {
            __state = _captureSpark;
            _captureSpark = CanCapture(__instance);
        }

        private static void Finalizer(bool __state) => _captureSpark = __state;
    }

    [HarmonyPatch(typeof(SwordSparkSpawner), nameof(SwordSparkSpawner.GetSwordSpark))]
    private static class SparkResult
    {
        private static void Postfix(Vector3 __0, SwordSpark __result)
        {
            if (!_captureSpark || __result == null)
                return;
            RememberImpact(__0);
            Send("spark", __0, ((int)__result.sparkType).ToString(CultureInfo.InvariantCulture));
        }
    }

    [HarmonyPatch(typeof(PenitentSword), "SpawnSingleBloodFX")]
    private static class NativeBlood
    {
        private static void Prefix(PenitentSword __instance, out BloodCapture __state)
        {
            __state = _blood;
            var spawner = CanCapture(__instance) ? BloodPool(__instance) : null;
            _blood = spawner != null ? new BloodCapture { Table = spawner.bloodVFXTable } : null;
        }

        private static void Postfix()
        {
            if (_blood?.Effect == null || _blood.Variant < 0)
                return;
            var transform = _blood.Effect.transform;
            Send("blood", transform.position, string.Format(CultureInfo.InvariantCulture, "{0}/{1}",
                _blood.Variant, transform.localScale.x < 0f ? -1 : 1));
        }

        private static void Finalizer(BloodCapture __state) => _blood = __state;
    }

    [HarmonyPatch(typeof(BloodVFXTable), nameof(BloodVFXTable.GetRandomElementOfType))]
    private static class BloodVariant
    {
        private static bool Prefix(BloodVFXTable __instance, ref BloodFXTableElement __result)
        {
            if (__instance != _replayBloodTable)
                return true;
            __result = __instance.bloodVFXList[_replayBloodIndex];
            return false;
        }

        private static void Postfix(BloodVFXTable __instance, BloodFXTableElement __result)
        {
            if (_blood != null && __instance == _blood.Table)
                _blood.Variant = __instance.bloodVFXList.IndexOf(__result);
        }
    }

    [HarmonyPatch(typeof(BloodSpawner), nameof(BloodSpawner.GetBloodFX))]
    private static class BloodResult
    {
        private static void Postfix(BloodSpawner __instance, GameObject __result)
        {
            if (_blood != null && __instance.bloodVFXTable == _blood.Table)
                _blood.Effect = __result;
        }
    }

    // Sierpes resolves the tongue collider on the host after the weapon query.
    internal static void PlayResolvedContact(Vector3 point, Hit hit)
    {
        var sword = LocalSword;
        if (sword == null)
            return;
        sword.GetSwordSparks((Vector2)point);
        if (!hit.DontSpawnBlood && BloodPool(sword) != null)
        {
            var attacker = hit.AttackingEntity;
            var remote = attacker != null ? attacker.GetComponent<OtherPlayerScript>() : null;
            var orientation = remote != null
                ? (remote.IsFacingRight ? EntityOrientation.Right : EntityOrientation.Left)
                : Core.Logic.Penitent.Status.Orientation;
            SpawnSingleBlood(sword, point, hit, orientation);
        }
    }

    internal static bool TryRouteAudio(EventInstance sound)
    {
        if (AudioPoint is not Vector3 point ||
            sound.getDescription(out var description) != FMOD.RESULT.OK ||
            description.isOneshot(out bool oneShot) != FMOD.RESULT.OK || !oneShot ||
            description.getPath(out string path) != FMOD.RESULT.OK || string.IsNullOrEmpty(path))
            return false;

        string key = Convert.ToBase64String(Encoding.UTF8.GetBytes(path)).Replace('/', '_');
        string dirt = sound.getParameterValue("Dirt", out float value, out _) == FMOD.RESULT.OK &&
            value >= 0f && value <= 1f ? value.ToString("R", CultureInfo.InvariantCulture) : "-";
        Send("audio", point, key + "/" + dirt);
        return true;
    }

    private static void Send(string effect, Vector3 point, string value)
    {
        if (Active)
            Main.Multiplayer.NetworkManager.SendPlayerAudio(Prefix + Room + "/" + effect + "/" +
                string.Format(CultureInfo.InvariantCulture, "{0:R}/{1:R}/{2:R}/{3}", point.x, point.y, point.z, value));
    }

    internal static void Receive(string message)
    {
        if (!Active)
            return;
        string prefix = Prefix + Room + "/";
        if (!message.StartsWith(prefix, StringComparison.Ordinal))
            return;

        string[] fields = message.Substring(prefix.Length).Split('/');
        if (fields.Length < 5 ||
            !InteractableSoundSync.TryNumber(fields[1], out float x) ||
            !InteractableSoundSync.TryNumber(fields[2], out float y) ||
            !InteractableSoundSync.TryNumber(fields[3], out float z))
            return;

        Vector3 point = new(x, y, z);
        switch (fields[0])
        {
            case "spark" when fields.Length == 5 && int.TryParse(fields[4], NumberStyles.None,
                CultureInfo.InvariantCulture, out int spark) && Enum.IsDefined(typeof(SwordSpark.SwordSparkType), spark):
                PlaySpark(point, (SwordSpark.SwordSparkType)spark);
                break;
            case "blood" when fields.Length == 6 && int.TryParse(fields[4], NumberStyles.None,
                CultureInfo.InvariantCulture, out int variant) && fields[5] is "1" or "-1":
                PlayBlood(point, variant, fields[5] == "1" ? 1f : -1f);
                break;
            case "audio" when fields.Length == 6:
                PlayAudio(point, fields[4], fields[5]);
                break;
        }
    }

    private static void PlaySpark(Vector3 point, SwordSpark.SwordSparkType type)
    {
        var spawner = Core.Logic?.Penitent?.SwordSparkSpawner;
        if (spawner == null)
            return;
        var previous = spawner.CurrentSwordSparkSpawningType;
        try
        {
            spawner.CurrentSwordSparkSpawningType = type;
            spawner.GetSwordSpark(point);
        }
        finally { spawner.CurrentSwordSparkSpawningType = previous; }
    }

    private static void PlayBlood(Vector3 point, int variant, float facing)
    {
        var sword = LocalSword;
        var spawner = sword != null ? BloodPool(sword) : null;
        var table = spawner != null ? spawner.bloodVFXTable : null;
        if (table == null || table.bloodVFXList == null || variant >= table.bloodVFXList.Count)
            return;
        var entry = table.bloodVFXList[variant];
        if (entry?.prefab == null)
            return;

        _replayBloodTable = table;
        _replayBloodIndex = variant;
        try
        {
            var blood = spawner.GetBloodFX(entry.type);
            if (blood != null)
            {
                blood.transform.localScale = new Vector3(facing, 1f, 1f);
                blood.transform.position = point;
            }
        }
        finally { _replayBloodTable = null; }
    }

    private static void PlayAudio(Vector3 point, string encoded, string dirt)
    {
        string path;
        try { path = Encoding.UTF8.GetString(Convert.FromBase64String(encoded.Replace('_', '/'))); }
        catch (FormatException) { return; }
        if (!path.StartsWith("event:/", StringComparison.OrdinalIgnoreCase) || Core.Audio == null)
            return;
        var sound = Core.Audio.CreateEvent(path, point);
        if (!sound.isValid())
            return;
        try
        {
            if (sound.getDescription(out var description) != FMOD.RESULT.OK ||
                description.isOneshot(out bool oneShot) != FMOD.RESULT.OK || !oneShot)
                return;
            if (InteractableSoundSync.TryNumber(dirt, out float value) && value >= 0f && value <= 1f)
                sound.setParameterValue("Dirt", value);
            PlayerAudioSyncManager.ApplySpatialAudio(sound, point);
            EnemyNativeEventStart.StartRemote(sound);
        }
        finally { sound.release(); }
    }
}

