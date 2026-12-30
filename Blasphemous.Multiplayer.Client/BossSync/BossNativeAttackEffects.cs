using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using Blasphemous.Multiplayer.Client.Players;
using Blasphemous.Multiplayer.Common;
using Blasphemous.ModdingAPI;
using Framework.Managers;
using Gameplay.GameControllers.Bosses.Amanecidas;
using Gameplay.GameControllers.Bosses.Quirce;
using Gameplay.GameControllers.Bosses.Quirce.Attack;
using Gameplay.GameControllers.Entities;
using HarmonyLib;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.BossSync;

internal static class BossNativeAttackEffects
{
    private const string ImpactEffectPrefix = "impact:";
    private const int MaxPendingEffects = 64;
    private const float EffectLifetime = 2f;
    private static readonly Queue<PendingEffect> PendingEffects = new();

    private struct PendingEffect
    {
        internal string Room;
        internal string BossId;
        internal string EffectId;
        internal Vector3 Position;
        internal Quaternion Rotation;
        internal float Range;
        internal float Expires;
    }
    private static readonly Dictionary<Component, Enemy> AttackOwners = new();
    private static readonly Dictionary<string, FieldInfo> InstantFields = new();
    private static readonly List<FieldInfo> AmanecidaSources = new();
    private static readonly List<FieldInfo> QuirceSources = new();
    private static readonly List<GameObject> NativeCopies = new();
    private static readonly MethodInfo ReuseObject = AccessTools.Method(typeof(PoolManager), "ReuseObject",
        new[] { typeof(GameObject), typeof(Vector3), typeof(Quaternion), typeof(bool), typeof(int) });
    private static Quirce _explosionOwner;
    private static BossInstantProjectileAttack _instantAttack;
    private static Amanecidas _instantOwner;
    private static List<GameObject> _instantImpacts;
    private static List<TileableBeamLauncher> _instantBeams;
    private static bool _replayingVisual;
    private static Enemy _areaImpactOwner;

    internal static bool SuppressesNativeAudio => _replayingVisual ||
        (_instantOwner != null && !IsHost);

    internal static bool IsObservedAreaImpact(Enemy owner) => _areaImpactOwner != null && _areaImpactOwner == owner;

    private static string Room => Core.LevelManager?.currentLevel?.LevelName;
    private static bool IsHost => Main.Multiplayer.SteamSessionManager.IsHost;

    static BossNativeAttackEffects()
    {
        foreach (var field in AccessTools.GetDeclaredFields(typeof(AmanecidasBehaviour)))
        {
            if (field.IsStatic)
                continue;
            if (field.FieldType == typeof(BossInstantProjectileAttack))
                InstantFields.Add(field.Name, field);
            if (field.FieldType == typeof(BossAreaSummonAttack) || field.FieldType == typeof(BossInstantProjectileAttack))
                AmanecidaSources.Add(field);
        }
        foreach (var field in AccessTools.GetDeclaredFields(typeof(QuirceBehaviour)))
            if (!field.IsStatic && field.FieldType == typeof(BossAreaSummonAttack))
                QuirceSources.Add(field);
    }

    internal static void ClearRoom()
    {
        foreach (var effect in NativeCopies)
            if (effect != null && effect.GetComponent<BossNativeEffectReplica>()?.IsNativeCopy == true)
                effect.SetActive(false);
        NativeCopies.Clear();
        PendingEffects.Clear();
        AttackOwners.Clear();
        _explosionOwner = null;
        _instantAttack = null;
        _instantOwner = null;
        _instantImpacts = null;
        _instantBeams = null;
        _areaImpactOwner = null;
    }

    private static bool SharedCombat(Enemy actor) => actor != null && !actor.Dead && EnemySync.CanShareAudio &&
        Main.Multiplayer.BossSyncManager.FindChoreographyEncounter(actor) is { IsFightStarted: true } fight &&
        !Main.Multiplayer.BossSyncManager.IsChoreographyPresenting(fight);

    private static Enemy GetAttackOwner(Component attack)
    {
        if (!EnemySync.CanShareAudio)
            return null;
        if (AttackOwners.TryGetValue(attack, out var cached) && cached != null)
            return cached;
        var actor = EnemyNativeEffects.FindOwner(attack);
        if (actor == null)
        {
            actor = Main.Multiplayer.BossSyncManager.FindOnlyEncounter(attack.gameObject)?.Boss;
            if (actor is Amanecidas amanecida && HasSource(AmanecidaSources, amanecida.Behaviour, attack) ||
                actor is Quirce quirce && HasSource(QuirceSources, quirce.Behaviour, attack))
                AttackOwners[attack] = actor;
            else
                return null;
        }
        else if (actor is Amanecidas or Quirce)
            AttackOwners[attack] = actor;
        else
            return null;
        return actor;
    }

    private static bool HasSource(List<FieldInfo> fields, Component behaviour, Component attack)
    {
        if (behaviour == null)
            return false;
        foreach (var field in fields)
            if (ReferenceEquals(field.GetValue(behaviour), attack))
                return true;
        return false;
    }

    private static void Observe(Enemy owner, GameObject effect, GameObject prefab)
    {
        if (effect == null || owner is not (Quirce or Amanecidas) || !SharedCombat(owner))
            return;
        if (BossChoreographySync.IsAuthority(owner))
            UniversalProjectileSync.ObserveNativeEffect(owner, effect, prefab, fastParticles: true, immediate: true);
        else if (BossChoreographySync.IsReplica(owner))
            Mark(effect, hide: true, nativeCopy: false, needsEnemySync: true);
    }

    private static void Mark(GameObject effect, bool hide, bool nativeCopy, bool needsEnemySync = false)
    {
        var replica = effect.GetComponent<BossNativeEffectReplica>() ?? effect.AddComponent<BossNativeEffectReplica>();
        replica.Set(hide, nativeCopy, needsEnemySync);
        if (!nativeCopy)
            return;
        NativeCopies.RemoveAll(copy => copy == null || !copy.activeInHierarchy);
        if (!NativeCopies.Contains(effect))
            NativeCopies.Add(effect);
    }

    private static void Send(Enemy owner, string effect, Transform pose, float range = 0f)
    {
        string id = BossSyncManager.GetBossId(owner);
        if (string.IsNullOrEmpty(id) || id.IndexOf('/') >= 0 || string.IsNullOrEmpty(effect))
            return;

        var point = pose.position;
        string packet = string.Format(CultureInfo.InvariantCulture,
            Protocol.NativeBossAttackEffectPrefix + "{0}/{1}/{2}/{3:R}/{4:R}/{5:R}/{6:R}/{7:R}",
            Room, id, effect, point.x, point.y, point.z, pose.eulerAngles.z, range);
        if (Encoding.UTF8.GetByteCount(packet) <= byte.MaxValue)
            BossPlayback.SendEffect(packet);
    }

    internal static void Receive(string message)
    {
        if (IsHost || Main.Multiplayer.NetworkManager.IsConnected != true)
            return;
        string[] parts = message.Substring(Protocol.NativeBossAttackEffectPrefix.Length).Split('/');
        if (parts.Length != 8 || parts[0] != Room ||
            !InteractableSoundSync.TryNumber(parts[3], out float x) || !InteractableSoundSync.TryNumber(parts[4], out float y) ||
            !InteractableSoundSync.TryNumber(parts[5], out float z) || !InteractableSoundSync.TryNumber(parts[6], out float angle) ||
            !InteractableSoundSync.TryNumber(parts[7], out float range))
            return;

        if (PendingEffects.Count == MaxPendingEffects)
            PendingEffects.Dequeue();
        PendingEffects.Enqueue(new PendingEffect
        {
            Room = parts[0],
            BossId = parts[1],
            EffectId = parts[2],
            Position = new Vector3(x, y, z),
            Rotation = Quaternion.Euler(0f, 0f, angle),
            Range = range,
            Expires = Time.unscaledTime + EffectLifetime
        });
    }

    internal static void UpdatePending()
    {
        if (PendingEffects.Count == 0 || IsHost || !EnemySync.CanShareAudio)
            return;
        for (int remaining = PendingEffects.Count; remaining > 0; remaining--)
        {
            var effect = PendingEffects.Dequeue();
            if (effect.Room != Room || Time.unscaledTime >= effect.Expires)
                continue;
            var boss = BossSyncManager.FindFight(effect.Room, effect.BossId)?.Boss;
            if (boss == null)
            {
                PendingEffects.Enqueue(effect);
                continue;
            }
            if (boss.Dead)
                continue;

            bool previous = _replayingVisual;
            _replayingVisual = true;
            try
            {
                Replay(boss, effect.EffectId, effect.Position, effect.Rotation, effect.Range);
            }
            catch (Exception exception)
            {
                ModLog.Warn($"[CoopBoss] Could not replay {effect.BossId}/{effect.EffectId}: {exception.GetBaseException().Message}");
            }
            finally
            {
                _replayingVisual = previous;
            }
        }
    }

    private static void Replay(Enemy boss, string effectId, Vector3 point, Quaternion rotation, float range)
    {
        if (boss is Quirce quirce && effectId == "explosion" && quirce.Behaviour?.vFXExplosion != null)
        {
            var effect = PoolManager.Instance.ReuseObject(quirce.Behaviour.vFXExplosion, point, rotation, true, 1)?.GameObject;
            if (effect != null)
                Mark(effect, hide: false, nativeCopy: true);
            return;
        }
        bool impact = effectId.StartsWith(ImpactEffectPrefix, StringComparison.Ordinal);
        string sourceId = impact ? effectId.Substring(ImpactEffectPrefix.Length) : effectId;
        if (boss is not Amanecidas amanecida || amanecida.Behaviour == null ||
            !InstantFields.TryGetValue(sourceId, out var sourceField) ||
            sourceField.GetValue(amanecida.Behaviour) is not BossInstantProjectileAttack source)
            return;

        if (impact)
        {
            if (source.instantiateOnHit == null)
                return;
            var effect = PoolManager.Instance.ReuseObject(source.instantiateOnHit, point, rotation,
                true, source.onHitVfxPoolSize)?.GameObject;
            if (effect != null)
            {
                if (effect.GetComponentInChildren<SpriteRenderer>() is SpriteRenderer sprite)
                    sprite.flipX = range == 1f;
                Mark(effect, hide: false, nativeCopy: true);
            }
            return;
        }
        if (range <= 0f || source.beamLauncherToUse == null)
            return;

        ReplayNativeBeam(source, point, rotation, range,
            beam => Mark(beam.gameObject, hide: false, nativeCopy: true));
    }

    internal static void ReplayNativeBeam(BossInstantProjectileAttack attack, Vector3 point, Quaternion rotation,
        float range, Action<TileableBeamLauncher> prepare = null)
    {
        if (attack.beamLauncherToUse == null || range <= 0f)
            return;
        var beamObject = PoolManager.Instance.ReuseObject(attack.beamLauncherToUse.gameObject, point, rotation,
            true, attack.beamLauncherPoolSize)?.GameObject;
        if (beamObject == null || beamObject.GetComponent<TileableBeamLauncher>() is not TileableBeamLauncher beam)
            return;

        prepare?.Invoke(beam);
        beam.maxRange = range;
        beam.TriggerBeamBodyAnim();
    }

    [HarmonyPatch(typeof(QuirceBehaviour), "RandomExplosions")]
    private static class QuirceExplosionSequence
    {
        private static void Postfix(QuirceBehaviour __instance, GameObject __4, Action __5, Action __6,
            ref IEnumerator __result)
        {
            if (__result == null || Main.Multiplayer?.NetworkManager.IsConnected != true)
                return;

            var owner = __instance.Quirce;
            // The multi-dash starts this visual coroutine separately and supplies no callbacks.
            __result = SharedCombat(owner) && !IsHost && __4 != null && __4 == __instance.vFXExplosion &&
                __5 == null && __6 == null ? Empty() : Track(__result, owner);
        }

        private static IEnumerator Empty() { yield break; }

        private static IEnumerator Track(IEnumerator original, Quirce owner)
        {
            try
            {
                while (true)
                {
                    var previous = _explosionOwner;
                    _explosionOwner = owner;
                    bool next;
                    try { next = original.MoveNext(); }
                    finally { _explosionOwner = previous; }

                    if (!next)
                        yield break;
                    yield return original.Current;
                }
            }
            finally { (original as IDisposable)?.Dispose(); }
        }
    }

    [HarmonyPatch]
    private static class QuirceExplosionEmission
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(QuirceBehaviour), "CreateExplosion");
            yield return AccessTools.EnumeratorMoveNext(AccessTools.DeclaredMethod(typeof(QuirceBehaviour), "RandomExplosions"));
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            bool direct = __originalMethod.DeclaringType == typeof(QuirceBehaviour);
            var replacement = AccessTools.DeclaredMethod(typeof(QuirceExplosionEmission),
                direct ? nameof(EmitFromBehaviour) : nameof(EmitFromSequence));
            var code = new List<CodeInstruction>(instructions);
            for (int i = 0; i < code.Count; i++)
            {
                var instruction = code[i];
                // These two call sites discard the returned pool instance.
                if (i + 1 < code.Count && instruction.Calls(ReuseObject) && code[i + 1].opcode == OpCodes.Pop)
                {
                    if (direct)
                        yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(instruction);
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = replacement;
                }
                yield return instruction;
            }
        }

        private static PoolManager.ObjectInstance EmitFromBehaviour(PoolManager pool, GameObject prefab, Vector3 point,
            Quaternion rotation, bool create, int size, QuirceBehaviour behaviour) =>
            Emit(pool, prefab, point, rotation, create, size, behaviour.Quirce);

        private static PoolManager.ObjectInstance EmitFromSequence(PoolManager pool, GameObject prefab, Vector3 point,
            Quaternion rotation, bool create, int size) =>
            Emit(pool, prefab, point, rotation, create, size, _explosionOwner);

        private static PoolManager.ObjectInstance Emit(PoolManager pool, GameObject prefab, Vector3 point,
            Quaternion rotation, bool create, int size, Quirce owner)
        {
            bool shared = SharedCombat(owner) && prefab != null && prefab == owner.Behaviour?.vFXExplosion;
            if (shared && !IsHost)
                return null;
            var scope = shared ? EnemyNativeEffects.Enter(owner, owner.transform) : default;
            try
            {
                var result = pool.ReuseObject(prefab, point, rotation, create, size);
                if (shared && IsHost && result?.GameObject != null)
                    Send(owner, "explosion", result.GameObject.transform);
                return result;
            }
            finally { EnemyNativeEffects.Exit(scope); }
        }
    }

    [HarmonyPatch(typeof(BossAreaSummonAttack), "InstantiateArea")]
    private static class SummonedArea
    {
        private static void Postfix(BossAreaSummonAttack __instance, GameObject __0, GameObject __result)
        {
            // This observer only replicates Quirce and Amanecida attacks.
            // The Warden's native coroutine already creates every flame locally.
            if (__instance.EntityOwner is Gameplay.GameControllers.Bosses.ElderBrother.ElderBrother)
                return;
            Observe(GetAttackOwner(__instance), __result, __0);
        }
    }

    [HarmonyPatch(typeof(BossInstantProjectileAttack), nameof(BossInstantProjectileAttack.Shoot),
        new[] { typeof(Vector2), typeof(Vector2) })]
    private static class InstantAttack
    {
        private static void Prefix(BossInstantProjectileAttack __instance,
            out InstantScope __state)
        {
            __state = new InstantScope { Attack = _instantAttack, Owner = _instantOwner, Beams = _instantBeams };
            _instantAttack = null;
            _instantOwner = null;
            _instantBeams = null;
            var owner = GetAttackOwner(__instance) as Amanecidas;
            if (SharedCombat(owner) && FindInstantField(owner, __instance) != null)
            {
                _instantAttack = __instance;
                _instantOwner = owner;
                if (IsHost && __instance.beamLauncherToUse != null)
                    _instantBeams = new List<TileableBeamLauncher>();
                __state.Audio = EnemyNativeEffects.Enter(owner, __instance.transform);
            }
        }

        private static void Postfix(BossInstantProjectileAttack __instance)
        {
            if (_instantBeams == null)
                return;
            string source = FindInstantField(_instantOwner, __instance);
            foreach (var beam in _instantBeams)
                if (beam != null && beam.maxRange > 0f)
                    Send(_instantOwner, source, beam.transform, beam.maxRange);
        }

        private static void Finalizer(InstantScope __state)
        {
            EnemyNativeEffects.Exit(__state.Audio);
            _instantAttack = __state.Attack;
            _instantOwner = __state.Owner;
            _instantBeams = __state.Beams;
        }

        private struct InstantScope
        {
            internal BossInstantProjectileAttack Attack;
            internal Amanecidas Owner;
            internal List<TileableBeamLauncher> Beams;
            internal EnemyNativeEffects.Scope Audio;
        }
    }

    private static string FindInstantField(Amanecidas owner, BossInstantProjectileAttack attack)
    {
        if (owner.Behaviour == null)
            return null;
        foreach (var field in InstantFields)
            if (ReferenceEquals(field.Value.GetValue(owner.Behaviour), attack))
                return field.Key;
        return null;
    }

    [HarmonyPatch(typeof(TileableBeamLauncher), nameof(TileableBeamLauncher.TriggerBeamBodyAnim))]
    private static class BeamEmission
    {
        private static void Postfix(TileableBeamLauncher __instance)
        {
            if (_instantOwner == null || _instantAttack?.beamLauncherToUse == null)
                return;
            if (!IsHost)
                Mark(__instance.gameObject, hide: true, nativeCopy: false);
            else
                _instantBeams?.Add(__instance);
        }
    }

    [HarmonyPatch(typeof(BossInstantProjectileAttack), "InstantiateObject")]
    private static class InstantEffect
    {
        private static void Postfix(DashAttackInstantiations __0, GameObject __result) =>
            Observe(_instantOwner, __result, __0.prefabToInstantiate);
    }

    [HarmonyPatch(typeof(BossInstantProjectileAttack), "DamageArea")]
    private static class InstantDamage
    {
        private struct DamageScope
        {
            internal bool Applied;
            internal LayerMask Mask;
            internal List<GameObject> PreviousImpacts;
        }

        private static bool Prefix(BossInstantProjectileAttack __instance, out DamageScope __state)
        {
            __state = default;
            if (_instantOwner == null || _instantAttack != __instance)
                return true;
            if (!IsHost)
                return false;

            __state = new DamageScope { Applied = true, Mask = __instance.damageMask, PreviousImpacts = _instantImpacts };
            _instantImpacts = __instance.instantiateOnHit != null ? new List<GameObject>() : null;
            foreach (var player in Main.Multiplayer.OtherPlayerManager.AllActivePlayers)
                if (player != null && !player.IsDead && player.Team == Main.Multiplayer.PlayerTeam &&
                    player.GetComponent<Collider2D>() is Collider2D collider && collider.isActiveAndEnabled)
                    __instance.damageMask = __instance.damageMask.value | (1 << collider.gameObject.layer);
            return true;
        }

        private static void Postfix(BossInstantProjectileAttack __instance, DamageScope __state)
        {
            if (!__state.Applied || _instantImpacts == null)
                return;
            string source = FindInstantField(_instantOwner, __instance);
            if (source == null)
                return;
            foreach (var effect in _instantImpacts)
                if (effect != null)
                {
                    var sprite = effect.GetComponentInChildren<SpriteRenderer>();
                    Send(_instantOwner, ImpactEffectPrefix + source, effect.transform, sprite != null && sprite.flipX ? 1f : 0f);
                }
        }

        private static void Finalizer(BossInstantProjectileAttack __instance, DamageScope __state)
        {
            if (!__state.Applied)
                return;
            __instance.damageMask = __state.Mask;
            _instantImpacts = __state.PreviousImpacts;
        }
    }

    [HarmonyPatch(typeof(PoolManager), "ReuseObject",
        new[] { typeof(GameObject), typeof(Vector3), typeof(Quaternion), typeof(bool), typeof(int) })]
    private static class InstantImpact
    {
        private static void Postfix(GameObject __0, PoolManager.ObjectInstance __result)
        {
            if (_instantImpacts != null && _instantAttack != null && __0 == _instantAttack.instantiateOnHit &&
                __result?.GameObject != null && !_instantImpacts.Contains(__result.GameObject))
                _instantImpacts.Add(__result.GameObject);
        }
    }

    [HarmonyPatch(typeof(BossSpawnedAreaAttack), nameof(BossSpawnedAreaAttack.Attack))]
    private static class AreaDamage
    {
        private static bool Prefix(BossSpawnedAreaAttack __instance, out Enemy __state)
        {
            __state = _areaImpactOwner;
            _areaImpactOwner = null;
            if (__instance.GetComponentInParent<BossNativeEffectReplica>()?.SuppressDamage == true)
                return false;

            var owner = UniversalProjectileSync.GetEffectOwner(__instance.gameObject);
            if (owner is (Quirce or Amanecidas) && BossChoreographySync.IsAuthority(owner))
                _areaImpactOwner = owner;
            return true;
        }

        private static void Finalizer(Enemy __state) => _areaImpactOwner = __state;
    }

    [HarmonyPatch(typeof(PoolManager.ObjectInstance), "Reuse", new[] { typeof(Vector3), typeof(Quaternion) })]
    private static class Reuse
    {
        private static void Prefix(PoolManager.ObjectInstance __instance)
        {
            if (__instance.GameObject != null)
                __instance.GameObject.GetComponent<BossNativeEffectReplica>()?.Restore();
        }
    }
}

internal sealed class BossNativeEffectReplica : MonoBehaviour
{
    private PooledEffectVisibility _visibility;
    private Collider2D[] _colliders;
    private bool[] _collisions;
    private TileableBeamLauncher _beam;
    private bool _playBeamSound;
    private bool _needsEnemySync;
    internal bool IsNativeCopy { get; private set; }
    internal bool SuppressDamage { get; private set; }

    internal void Set(bool hide, bool nativeCopy, bool needsEnemySync)
    {
        Restore();
        IsNativeCopy = nativeCopy;
        _needsEnemySync = needsEnemySync;
        SuppressDamage = true;
        _beam = GetComponent<TileableBeamLauncher>();
        if (_beam != null)
        {
            _playBeamSound = _beam.hasSfxOnActivation;
            _beam.hasSfxOnActivation = false;
        }
        if (nativeCopy)
        {
            _colliders = GetComponentsInChildren<Collider2D>(true);
            _collisions = new bool[_colliders.Length];
            for (int i = 0; i < _colliders.Length; i++)
                _collisions[i] = _colliders[i].enabled;
        }
        if (hide)
            _visibility.Capture(gameObject);
        LateUpdate();
    }

    private void LateUpdate()
    {
        if (!SuppressDamage)
            return;
        if (!EnemySync.CanShareAudio || (_needsEnemySync && !EnemySync.IsRoomSyncActive))
        {
            if (IsNativeCopy)
                gameObject.SetActive(false);
            Restore();
            return;
        }
        if (_colliders != null)
            foreach (var collider in _colliders)
                if (collider != null && collider.enabled)
                    collider.enabled = false;
        _visibility.Hide();
    }

    private void OnDisable() => Restore();

    internal void Restore()
    {
        _visibility.Restore();
        if (_beam != null)
            _beam.hasSfxOnActivation = _playBeamSound;
        if (_colliders != null)
            for (int i = 0; i < _colliders.Length; i++)
                if (_colliders[i] != null)
                    _colliders[i].enabled = _collisions[i];
        _colliders = null;
        _collisions = null;
        _beam = null;
        _needsEnemySync = false;
        IsNativeCopy = false;
        SuppressDamage = false;
    }
}
