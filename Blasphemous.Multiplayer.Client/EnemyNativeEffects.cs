using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using DG.Tweening;
using FMOD.Studio;
using Framework.FrameworkCore;
using Framework.Managers;
using AmanecidaBeamAttack = Gameplay.GameControllers.Bosses.Amanecidas.AmanecidaBeamAttack;
using BejeweledDivineBeam = Gameplay.GameControllers.Bosses.BejeweledSaint.Attack.BejeweledDivineBeam;
using BurntFaceBeamAttack = Gameplay.GameControllers.Bosses.BurntFace.Rosary.BurntFaceBeamAttack;
using Gameplay.GameControllers.Bosses.Quirce.Attack;
using SnakeBeamAttack = Gameplay.GameControllers.Bosses.Snake.SnakeBeamAttack;
using Gameplay.GameControllers.Enemies.BellGhost;
using Gameplay.GameControllers.Enemies.CowardTrapper.Attack;
using Gameplay.GameControllers.Enemies.Framework.Attack;
using Gameplay.GameControllers.Enemies.Framework.IA;
using Gameplay.GameControllers.Entities;
using Gameplay.GameControllers.Entities.Animations;
using Gameplay.GameControllers.Entities.Audio;
using Gameplay.GameControllers.Entities.StateMachine;
using Gameplay.GameControllers.Entities.Weapon;
using HarmonyLib;
using HutongGames.PlayMaker;
using NodeCanvas.Framework;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client;

[HarmonyPatch]
internal static class EnemyNativeEffects
{
    private static Enemy _owner;
    private static Transform _emitter;
    private static readonly Dictionary<ushort, OpCode> OpCodeLookup = BuildOpCodeLookup();
    private static readonly Dictionary<GameObject, Enemy> DetachedOwners = new();
    private static readonly List<GameObject> RetiredEffects = new();
    private static readonly AccessTools.FieldRef<EntityAudio, Entity> AudioOwner =
        AccessTools.FieldRefAccess<EntityAudio, Entity>("Owner");

    internal static Enemy Owner => _owner;
    internal static Transform Emitter => _emitter;
    internal static bool IsAudioFor(EntityAudio audio, Enemy enemy) => AudioOwner(audio) == enemy;

    internal struct Scope
    {
        internal bool Entered;
        internal Enemy PreviousOwner;
        internal Transform PreviousEmitter;
    }

    private static IEnumerable<MethodBase> TargetMethods()
    {
        foreach (var type in AccessTools.GetTypesFromAssembly(typeof(Enemy).Assembly))
        {
            if (type.ContainsGenericParameters)
                continue;
            bool animator = typeof(EnemyAnimatorInyector).IsAssignableFrom(type);
            bool attack = typeof(EnemyAttack).IsAssignableFrom(type);
            bool weapon = typeof(Weapon).IsAssignableFrom(type);
            bool audio = typeof(EntityAudio).IsAssignableFrom(type) || type == typeof(DemakeEnemyAudio);
            bool routine = typeof(Enemy).IsAssignableFrom(type) || typeof(EnemyBehaviour).IsAssignableFrom(type) ||
                type == typeof(Entity) || type == typeof(Weapon) || type == typeof(StateMachine);
            bool enemyComponent = typeof(Component).IsAssignableFrom(type) &&
                type.Namespace != null &&
                (type.Namespace.StartsWith("Gameplay.GameControllers.Enemies.", StringComparison.Ordinal) ||
                 type.Namespace.StartsWith("Gameplay.GameControllers.Bosses.", StringComparison.Ordinal));
            if (!animator && !attack && !routine && !weapon && !audio && !enemyComponent)
                continue;
            foreach (var method in AccessTools.GetDeclaredMethods(type))
            {
                if (method.IsAbstract || method.IsStatic || method.IsSpecialName || method.ContainsGenericParameters ||
                    method.GetMethodBody() == null)
                    continue;
                // Weapon.FixedUpdate only calls the empty OnFixedUpdate in this game.
                if (type == typeof(Weapon) && method.Name == "FixedUpdate")
                    continue;
                if ((animator && method.IsPublic && method.ReturnType == typeof(void)) ||
                    (attack && (method.Name == "Shoot" || method.Name == "SummonAreas" || method.Name == "InstantiateArea" ||
                        method.Name == "InstantiateObject")) ||
                    (weapon && (method.Name == "OnEnter" || method.Name == "AttackAreaOnEnter" || method.Name == "Attack")) ||
                    (audio && method.Name.StartsWith("Play", StringComparison.Ordinal)) ||
                    (type == typeof(CowardTrap) && (method.Name == "Damage" || method.Name == "Dispose")) ||
                    (routine && (method.Name == "Update" || method.Name == "FixedUpdate" || method.Name == "LateUpdate")) ||
                    ((enemyComponent || weapon || type == typeof(Entity) || type == typeof(SimpleVFX)) &&
                     CallsNativeAudio(method)))
                    yield return method;
            }
        }
        yield return AccessTools.DeclaredMethod(typeof(GraphOwner), "UpdateBehaviour");
        foreach (var method in AccessTools.GetDeclaredMethods(typeof(GraphOwner)))
            if (method.Name == "StartBehaviour" && !method.IsStatic && method.GetMethodBody() != null)
                yield return method;
        yield return AccessTools.DeclaredMethod(typeof(FMODUnity.StudioEventEmitter), nameof(FMODUnity.StudioEventEmitter.Play));
    }

    private static Dictionary<ushort, OpCode> BuildOpCodeLookup()
    {
        var lookup = new Dictionary<ushort, OpCode>();
        foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
            if (field.GetValue(null) is OpCode opcode)
                lookup[unchecked((ushort)opcode.Value)] = opcode;
        return lookup;
    }

    private static bool CallsNativeAudio(MethodBase caller) => CallsMethod(caller, IsNativeAudioMethod);

    internal static bool CallsMethod(MethodBase caller, Func<MethodBase, bool> matches)
    {
        MethodBody body;
        try { body = caller.GetMethodBody(); }
        catch { return false; }
        byte[] il = body?.GetILAsByteArray();
        if (il == null)
            return false;

        int offset = 0;
        while (offset < il.Length)
        {
            ushort value = il[offset++];
            if (value == 0xFE && offset < il.Length)
                value = (ushort)(0xFE00 | il[offset++]);
            if (!OpCodeLookup.TryGetValue(value, out var opcode))
                return false;

            int operandOffset = offset;
            if (opcode.OperandType == OperandType.InlineMethod && operandOffset + 4 <= il.Length)
            {
                int token = BitConverter.ToInt32(il, operandOffset);
                try
                {
                    MethodBase target = caller.Module.ResolveMethod(token,
                        caller.DeclaringType?.GetGenericArguments(),
                        caller.IsGenericMethod ? caller.GetGenericArguments() : null);
                    if (target != null && matches(target))
                        return true;
                }
                catch { }
            }

            offset += GetOperandSize(opcode.OperandType, il, operandOffset);
            if (offset > il.Length)
                return false;
        }
        return false;
    }

    private static bool IsNativeAudioMethod(MethodBase method)
    {
        if (method == null)
            return false;
        if (method.DeclaringType == typeof(EventInstance))
            return method.Name == "start";
        if (method.DeclaringType == typeof(FMODUnity.RuntimeManager))
            return method.Name == "PlayOneShot" || method.Name == "PlayOneShotAttached";
        if (method.DeclaringType != typeof(FMODAudioManager))
            return false;
        return method.Name.StartsWith("Play", StringComparison.Ordinal) ||
            method.Name.StartsWith("EventOneShot", StringComparison.Ordinal) ||
            method.Name == "CreateCatalogEvent" || method.Name == "CreateEvent";
    }

    private static int GetOperandSize(OperandType operandType, byte[] il, int offset)
    {
        switch (operandType)
        {
            case OperandType.InlineNone: return 0;
            case OperandType.ShortInlineBrTarget:
            case OperandType.ShortInlineI:
            case OperandType.ShortInlineVar: return 1;
            case OperandType.InlineVar: return 2;
            case OperandType.InlineI8:
            case OperandType.InlineR: return 8;
            case OperandType.InlineSwitch:
                if (offset + 4 > il.Length) return il.Length - offset;
                int count = BitConverter.ToInt32(il, offset);
                return count < 0 || count > (il.Length - offset - 4) / 4 ? il.Length - offset : 4 + count * 4;
            default: return 4;
        }
    }

    private static void Prefix(Component __instance, out Scope __state)
    {
        __state = default;
        if (!EnemySync.CanShareAudio && !EnemySync.HasAuthoritativeTargets)
            return;
        __state = Enter(FindOwner(__instance), __instance.transform);
    }

    private static void Finalizer(Scope __state) => Exit(__state);

    internal static Enemy FindOwner(Component component)
    {
        if (component == null)
            return null;
        // These pooled attacks set their own owner after reuse. Only bypass
        // the normal search if that live owner and the spawn record agree.
        // Projectiles may change owner on deflection and keep their own path.
        if (component is Weapon weapon)
        {
            Entity nativeOwner = weapon switch
            {
                SnakeBeamAttack snake => snake.BeamAttackOwner,
                BurntFaceBeamAttack face => face.BeamAttackOwner,
                AmanecidaBeamAttack dawn => dawn.BeamAttackOwner,
                BossSpawnedAreaAttack or BejeweledDivineBeam => weapon.WeaponOwner,
                _ => null
            };
            if (nativeOwner is Enemy boss && boss != null)
            {
                bool known = DetachedOwners.TryGetValue(weapon.gameObject, out var registered) && registered == boss;
#if COOP_DEBUG_TOOLS
                if (weapon is BossSpawnedAreaAttack && boss is Gameplay.GameControllers.Bosses.ElderBrother.ElderBrother)
                    WardenFlameTiming.OwnerLookup(known);
#endif
                if (known) return boss;
            }
        }

        var source = component as Enemy ?? (component as Trait)?.EntityOwner as Enemy ??
            (component is EntityAudio audio ? AudioOwner(audio) as Enemy : null) ??
            component.GetComponentInParent<Enemy>() ?? UniversalProjectileSync.GetHitOwner(component.gameObject) as Enemy ??
            BossSync.BossChoreographySync.FindPartOwner(component.gameObject);
        if (source == null && component.GetComponentInParent<ProjectileWeapon>() is ProjectileWeapon projectile &&
            projectile != null)
            source = UniversalProjectileSync.OwnerOf(projectile) as Enemy;
        if (source != null)
            return source;
        return FindDetachedOwner(component.gameObject);
    }

    internal static Enemy FindDetachedOwner(GameObject effect)
    {
        for (Transform node = effect != null ? effect.transform : null; node != null; node = node.parent)
            if (DetachedOwners.TryGetValue(node.gameObject, out var owner) && owner != null)
                return owner;
        return null;
    }

    internal static Scope Enter(Enemy source, Transform emitter)
    {
        if (source == null || (!EnemySync.CanShareAudio && !EnemySync.IsAuthoritativeEnemy(source)))
            return default;
        var scope = new Scope { Entered = true, PreviousOwner = _owner, PreviousEmitter = _emitter };
        _owner = source;
        _emitter = emitter;
        return scope;
    }

    internal static void Exit(Scope scope)
    {
        if (!scope.Entered)
            return;
        _owner = scope.PreviousOwner;
        _emitter = scope.PreviousEmitter;
    }

    internal static void Observe(GameObject effect, GameObject prefab)
    {
        UniversalProjectileSync.ObserveSecondary(effect, prefab);
        if (effect == null || _owner == null)
            return;

        if (EnemySync.CanShareAudio && effect.GetComponentInParent<Enemy>() == null)
        {
            if (DetachedOwners.Count >= 512)
            {
                foreach (var entry in DetachedOwners)
                    if (entry.Key == null || entry.Value == null || !entry.Key.activeInHierarchy)
                        RetiredEffects.Add(entry.Key);
                foreach (var retired in RetiredEffects)
                    DetachedOwners.Remove(retired);
                RetiredEffects.Clear();
            }
            if (DetachedOwners.Count < 512)
                DetachedOwners[effect] = _owner;
        }
        bool bossImpact = BossSync.BossNativeAttackEffects.IsObservedAreaImpact(_owner);
        bool bossEffect = bossImpact || BossSync.CrisantaSync.IsAuthority(_owner) ||
            BossSync.MelquiadesSync.IsAuthority(_owner);
        if ((bossEffect || EnemySync.IsAuthoritativeEnemy(_owner)) && !UniversalProjectileSync.IsCapturingImpact)
            UniversalProjectileSync.ObserveNativeEffect(_owner, effect, prefab, fastParticles: true, immediate: bossEffect);
    }

    internal static void Retire(GameObject effect) => DetachedOwners.Remove(effect);

    internal static void ClearAudioSources()
    {
        DetachedOwners.Clear();
        EnemyNativeEventStart.ClearOrigins();
    }
}

[HarmonyPatch(typeof(EventInstance), "start")]
internal static class EnemyNativeEventStart
{
    private struct Origin
    {
        internal EventInstance Sound;
        internal Enemy Owner;
        internal Transform Emitter;
        internal bool Attached;
    }

    private static readonly Dictionary<IntPtr, Origin> Origins = new();
    private static readonly List<IntPtr> RetiredOrigins = new();
    [ThreadStatic]
    private static bool _startingRemote;

    internal static bool IsShareablePath(string path, bool hasOwner) =>
        !string.IsNullOrEmpty(path) &&
        (path.StartsWith("event:/SFX/Enemies/", StringComparison.OrdinalIgnoreCase) ||
         path.StartsWith("event:/SFX/Bosses/", StringComparison.OrdinalIgnoreCase) ||
         path.Equals("event:/Key Event/Pietat WakeUp", StringComparison.OrdinalIgnoreCase) ||
         path.Equals("event:/Key Event/Pietat Sleeping", StringComparison.OrdinalIgnoreCase) ||
         path.Equals("event:/Key Event/Acolyte Intro", StringComparison.OrdinalIgnoreCase) ||
         path.Equals("event:/Key Event/BellCarrier Intro", StringComparison.OrdinalIgnoreCase) ||
         (hasOwner && (path.StartsWith("event:/SFX/", StringComparison.OrdinalIgnoreCase) ||
                       path.StartsWith("event:/Key Event/", StringComparison.OrdinalIgnoreCase))));

    internal static void Bind(EventInstance sound, Enemy owner, Transform emitter, bool attached = false)
    {
        if (owner == null || !sound.isValid() || !EnemySync.CanShareAudio)
            return;
        if (Origins.Count >= 1024)
        {
            foreach (var entry in Origins)
                if (!entry.Value.Sound.isValid())
                    RetiredOrigins.Add(entry.Key);
            foreach (var handle in RetiredOrigins)
                Origins.Remove(handle);
            RetiredOrigins.Clear();
        }
        if (Origins.Count < 1024)
            Origins[sound.handle] = new Origin { Sound = sound, Owner = owner, Emitter = emitter, Attached = attached };
    }

    internal static void ClearOrigins() => Origins.Clear();

    internal static void StartRemote(EventInstance sound)
    {
        bool previous = _startingRemote;
        _startingRemote = true;
        try { sound.start(); }
        finally { _startingRemote = previous; }
    }

    internal static void PlayUnshared(TweenCallback callback)
    {
        bool previous = _startingRemote;
        _startingRemote = true;
        try { callback(); }
        finally { _startingRemote = previous; }
    }

    private static bool Prefix(EventInstance __instance, ref FMOD.RESULT __result)
    {
        if (_startingRemote || (!BossSync.BossNativeAttackEffects.SuppressesNativeAudio &&
            !WorldNativeAudioSync.SuppressRestoredOneShot(__instance)))
            return true;
        __result = FMOD.RESULT.OK;
        return false;
    }

    private static void Postfix(EventInstance __instance, FMOD.RESULT __result)
    {
        if (_startingRemote || BossSync.BossNativeAttackEffects.SuppressesNativeAudio ||
            __result != FMOD.RESULT.OK || !EnemySync.CanShareAudio ||
            WorldNativeAudioSync.SuppressRestoredOneShot(__instance) ||
            Main.Multiplayer.BossSyncManager.IsApplyingRemoteDamage ||
            !__instance.isValid())
            return;
        if (WorldNativeAudioSync.TrackNativeStart(__instance) || SwordImpactSync.TryRouteAudio(__instance) ||
            PenitentSkillVisualSync.InNativeSkillImpact)
            return;

        var enemy = EnemyNativeEffects.Owner ?? EnemyAudioVisibility.Owner;
        var emitter = EnemyNativeEffects.Emitter;
        if (Origins.TryGetValue(__instance.handle, out var bound))
        {
            enemy = bound.Owner != null ? bound.Owner : enemy;
            emitter = bound.Emitter != null ? bound.Emitter : emitter;
        }
        if (__instance.getDescription(out var description) != FMOD.RESULT.OK ||
            description.getPath(out string path) != FMOD.RESULT.OK ||
            Players.NativeDefenseScope.OwnsSound(path) ||
            !IsShareablePath(path, enemy != null))
            return;

        if (emitter == null && enemy != null)
            emitter = enemy.transform;
        if (EnemyDeferredAudio.TryRouteImpact(path, EnemyLoopAudioSync.GetPoint(__instance, emitter)))
            return;
        EnemyLoopAudioSync.TrackStarted(__instance, description, emitter, path, attached: bound.Attached,
            mixLocally: EnemyAudioVisibility.MixesLocally(enemy));
    }
}

[HarmonyPatch(typeof(EventDescription), "createInstance")]
internal static class EnemyAudioInstanceOrigin
{
    private static void Postfix(EventInstance __0, FMOD.RESULT __result)
    {
        if (__result == FMOD.RESULT.OK)
            EnemyNativeEventStart.Bind(__0, EnemyNativeEffects.Owner, EnemyNativeEffects.Emitter);
    }
}

[HarmonyPatch]
internal static class EnemyAudioAttachment
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        foreach (var method in AccessTools.GetDeclaredMethods(typeof(FMODUnity.RuntimeManager)))
            if (method.Name == "AttachInstanceToGameObject")
                yield return method;
    }

    private static void Postfix(EventInstance __0, Transform __1)
    {
        if (EnemySync.CanShareAudio)
            EnemyNativeEventStart.Bind(__0, EnemyNativeEffects.FindOwner(__1), __1, attached: true);
    }
}

[HarmonyPatch]
internal static class NativePlayMakerAudio
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        foreach (string name in new[] { "AudioOneShot", "AudioPlayNamedSound" })
        {
            var type = AccessTools.TypeByName("Tools.Playmaker.Action." + name);
            var method = type != null ? AccessTools.DeclaredMethod(type, "OnEnter") : null;
            if (method != null)
                yield return method;
        }
    }

    private struct AudioScope
    {
        internal bool Entered;
        internal EnemyNativeEffects.Scope Enemy;
        internal WorldNativeAudioSync.Context World;
    }

    private static void Prefix(FsmStateAction __instance, out AudioScope __state)
    {
        var emitter = __instance.Owner != null ? __instance.Owner.transform : null;
        __state = new AudioScope { Entered = true, World = WorldNativeAudioSync.EnterPlayMaker(emitter) };
        if (emitter != null && EnemySync.CanShareAudio)
            __state.Enemy = EnemyNativeEffects.Enter(EnemyNativeEffects.FindOwner(emitter), emitter);
    }

    private static void Finalizer(AudioScope __state)
    {
        if (!__state.Entered)
            return;
        EnemyNativeEffects.Exit(__state.Enemy);
        WorldNativeAudioSync.Restore(__state.World);
    }
}

[HarmonyPatch(typeof(FMODUnity.RuntimeManager), "PathToGUID", typeof(string))]
internal static class EnemyPontiffAudioAliases
{
    private const string Legacy = "event:/SFX/Enemies/PontiffHusk/";
    private const string Current = "event:/SFX/Bosses/PontiffHusk/";

    private static readonly HashSet<string> MovedEvents = new(StringComparer.OrdinalIgnoreCase)
    {
        "PontiffHuskMeleAttack", "PontiffHuskMeleDeath", "PontiffHuskRangedAttack",
        "PontiffHuskRangedDeath", "PontiffHuskVanishIn", "PontiffHuskVanishOut"
    };

    private static void Prefix(ref string __0)
    {
        if (__0 == null || !__0.StartsWith(Legacy, StringComparison.OrdinalIgnoreCase) || !EnemySync.CanShareAudio)
            return;
        string name = __0.Substring(Legacy.Length);
        if (!MovedEvents.Contains(name))
            return;

        // Keep the native path when the loaded banks still contain it.
        var studio = FMODUnity.RuntimeManager.StudioSystem;
        string current = Current + name;
        if (studio.getEvent(__0, out _) == FMOD.RESULT.ERR_EVENT_NOTFOUND &&
            studio.getEvent(current, out _) == FMOD.RESULT.OK)
            __0 = current;
    }
}

[HarmonyPatch(typeof(FMODAudioManager), "PlaySfx", typeof(string), typeof(float))]
internal static class EnemyDeferredAudio
{
    private static string _shotId;
    private static string _explicitImpactSound;

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var bind = AccessTools.DeclaredMethod(typeof(EnemyDeferredAudio), nameof(Bind));
        foreach (var instruction in instructions)
        {
            if (instruction.operand is MethodInfo method && method.DeclaringType == typeof(TweenSettingsExtensions) &&
                method.Name == nameof(TweenSettingsExtensions.OnComplete))
            {
                yield return new CodeInstruction(OpCodes.Ldarg_1).MoveLabelsFrom(instruction);
                yield return new CodeInstruction(OpCodes.Call, bind);
            }
            yield return instruction;
        }
    }

    private static TweenCallback Bind(TweenCallback callback, string sound)
    {
        var owner = EnemyNativeEffects.Owner;
        string shotId = UniversalProjectileSync.CurrentImpactId;
        Vector3? swordPoint = SwordImpactSync.AudioPoint;
        var world = WorldNativeAudioSync.CaptureDelayed();
        bool worldScoped = WorldNativeAudioSync.HasContext(world);
        if (owner == null && shotId == null && !swordPoint.HasValue && !worldScoped)
            return callback;

        var emitter = EnemyNativeEffects.Emitter;
        string explicitSound = UniversalProjectileSync.CurrentImpactSound == sound ? sound : null;
        int epoch = EnemyLoopAudioSync.RoomEpoch;
        return () =>
        {
            if (epoch != EnemyLoopAudioSync.RoomEpoch)
            {
                if (!worldScoped)
                    EnemyNativeEventStart.PlayUnshared(callback);
                return;
            }
            var scope = EnemyNativeEffects.Enter(owner, emitter);
            var previousWorld = WorldNativeAudioSync.Set(world);
            string previousShot = _shotId;
            string previousSound = _explicitImpactSound;
            Vector3? previousSwordPoint = SwordImpactSync.AudioPoint;
            _shotId = shotId;
            _explicitImpactSound = explicitSound;
            SwordImpactSync.AudioPoint = swordPoint;
            try { callback(); }
            finally
            {
                _shotId = previousShot;
                _explicitImpactSound = previousSound;
                SwordImpactSync.AudioPoint = previousSwordPoint;
                WorldNativeAudioSync.Restore(previousWorld);
                EnemyNativeEffects.Exit(scope);
            }
        };
    }

    internal static bool TryRouteImpact(string path, Vector3 position)
    {
        string shot = UniversalProjectileSync.CurrentImpactId ?? _shotId;
        if (shot == null)
            return false;
        string explicitSound = UniversalProjectileSync.CurrentImpactSound ?? _explicitImpactSound;
        if (path != explicitSound && (string.IsNullOrEmpty(explicitSound) ||
            !path.EndsWith("/" + explicitSound, StringComparison.OrdinalIgnoreCase)))
            UniversalProjectileSync.SendImpactSound(shot, path, position);
        return true;
    }
}
