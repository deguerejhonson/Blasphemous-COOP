
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using Blasphemous.Multiplayer.Client.Players;
using Blasphemous.Multiplayer.Client.Audio;
using Gameplay.GameControllers.Penitent.Attack;
using Gameplay.GameControllers.Penitent.Abilities;
using Gameplay.GameControllers.Effects.Entity.BlobShadow;
using Gameplay.GameControllers.Effects.Player.GhostTrail;
using Blasphemous.Multiplayer.Client.BossSync;
using Framework.FrameworkCore;
using Framework.Inventory;
using Framework.Managers;
using Framework.Pooling;
using Gameplay.GameControllers.Bosses.CommonAttacks;
using Gameplay.GameControllers.Bosses.Quirce.Attack;
using Gameplay.GameControllers.Enemies.BellGhost;
using Gameplay.GameControllers.Enemies.Framework.Damage;
using Gameplay.GameControllers.Entities;
using Gameplay.GameControllers.Entities.MiriamPortal;
using Gameplay.GameControllers.Entities.MiriamPortal.AI;
using Gameplay.GameControllers.Entities.Weapon;
using Gameplay.GameControllers.Penitent;
using Gameplay.GameControllers.Penitent.Prayers;
using HarmonyLib;
using Tools.Level.Layout;
using UnityEngine;
using MasterShaderEffects = Gameplay.GameControllers.Effects.Entity.MasterShaderEffects;

namespace Blasphemous.Multiplayer.Client;

[HarmonyPatch]
internal sealed class PenitentSkillVisualSync : MonoBehaviour
{
    internal const string Prefix = "coop/skill-fx/";
    private const string TrailRoute = "trail/";
    private const int Limit = 128;
    private const float Timeout = 0.65f;
    private const float TrailTimeout = 2f;
    private const float TrailPositionTolerance = 0.06f;
    private const string TrailPalette = "_PaletteTex";

    [HarmonyPostfix]
    [HarmonyPatch(typeof(LevelInitializer), "ColorizePlayer")]
    private static void OnPlayerColorized(LevelInitializer __instance)
    {
        var players = Main.Multiplayer?.OtherPlayerManager;
        if (players == null || __instance != Core.Logic?.CurrentLevelConfig)
            return;
        foreach (var player in players.AllActivePlayers)
            if (player != null)
                player.RefreshLevelColor();
    }

    internal static void ApplyLevelColor(SpriteRenderer renderer)
    {
        var level = Core.Logic?.CurrentLevelConfig;
        var material = renderer.sharedMaterial;
        if (level == null || material == null || !material.HasProperty("_ColorizeStrength"))
            return;

        // The native Penitent uses ColorizePlayer independently of the generic Start opt-in.
        var effects = renderer.GetComponent<MasterShaderEffects>();
        if (effects == null)
            effects = renderer.gameObject.AddComponent<MasterShaderEffects>();
        effects.applyLevelEffects = false;
        if (Math.Abs(level.colorizeAmount) < Mathf.Epsilon)
            effects.DeactivateColorize();
        else
            level.ApplyLevelColorEffects(effects);
    }

    private sealed class NativeFrame
    {
        internal int Id;
        internal SpriteRenderer Renderer;
        internal string LastSample;
        internal float Refresh;
    }

    private sealed class RemoteFrame
    {
        internal SpriteRenderer Renderer;
        internal RemoteTransformSmoother Smoother;
        internal float Expires;
        internal Material DefaultMaterial;
        internal bool FollowsPenitent;
        internal float TrailFade;
        internal int TrailFrame;
    }

    private struct PendingTrail
    {
        internal string[] Fields;
        internal Vector2? Origin;
        internal float Fade;
        internal float ReceivedAt;
        internal float Deadline;
        internal int PositionEpoch;
    }

    private static readonly Dictionary<GameObject, List<NativeFrame>> Native = new();
    private static readonly HashSet<GameObject> SkillObjects = new();
    private static readonly HashSet<SpriteRenderer> ObservedRenderers = new();
    private static readonly Dictionary<string, Material> Materials = new();
    private static readonly List<GameObject> Retired = new();
    private static readonly HashSet<BossAreaSummonAttack> MiriamPillars = new();
    private static readonly MethodInfo GetZambraPrayer =
        AccessTools.PropertyGetter(typeof(ZambraTearsHarvestEffect), "TearsHarvestPrayer");
    private static GameObject _activeLungeSlash;
    private static int _nextId;
    private static int _scope;
    private static int _impactScope;
    private static int _creatingPool;
    private static Transform _effectSource;
    private static float _nextUpdate;
    private static float _nextSpriteLookup;
    private static float _nextMaterialLookup;
    private readonly Dictionary<int, RemoteFrame> _remote = new();
    private readonly Dictionary<Material, Material> _trailMaterials = new();
    private readonly List<int> _expired = new();
    private readonly Queue<PendingTrail> _pendingTrails = new();
    private readonly Queue<PendingTrail> _pendingWorldTrails = new();
    private OtherPlayerScript _trailPlayer;
    private Vector2? _previousTrailPosition;
    private int _trailPositionEpoch;
#if COOP_DEBUG_TOOLS
    private static readonly HashSet<uint> LoggedTrailCapture = new();
    private readonly HashSet<uint> loggedTrailReplay = new();
#endif

    internal static bool InNativeSkill => _scope > 0 && _creatingPool == 0 &&
        (_impactScope > 0 || EnemyNativeEffects.Owner == null) && CanSend;
    internal static bool InNativeSkillImpact => _impactScope > 0 && InNativeSkill;
    internal static Transform EffectSource => InNativeSkill ? _effectSource : null;

    private static bool CanSend => Main.Multiplayer?.NetworkManager?.IsConnected == true &&
        Main.Multiplayer.CurrentlyInLevel && Core.LevelManager?.InsideChangeLevel == false;

    [HarmonyPatch]
    private static class NativeSkillScope
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (string entry in new[]
            {
                "Gameplay.GameControllers.Penitent.Abilities.PrayerUse:StartUsingPrayer",
                "Framework.Inventory.PrayerUseVfx:InstantiateEffect",
                "Gameplay.GameControllers.AnimationBehaviours.Player.Prayer.PR202TeleportBehaviour:SpawnVfx",
                "Gameplay.GameControllers.AnimationBehaviours.Player.Prayer.HighWillsRespawnBehaviour:OnStateEnter",
                "Gameplay.GameControllers.Entities.MiriamPortal.AI.MiriamPortalPrayerAttackState:OnStateEnter",
                "PenitentCancelEffect:PlayCancelEffect",
                "Gameplay.GameControllers.Entities.Guardian.GuardianPrayerWeapon:SpawnVfx",
                "Gameplay.GameControllers.Entities.MiriamPortal.AI.MiriamPortalPrayerBehaviour:CheckAndSpawnLandingVfx",
                "Gameplay.GameControllers.Penitent.Abilities.RangeAttack:InstanceProjectile",
                "Gameplay.GameControllers.Penitent.Abilities.RangeAttack:InstantiateExplosion",
                "Gameplay.GameControllers.Penitent.Attack.RangeAttackProjectile:Vanish",
                "Gameplay.GameControllers.Penitent.Abilities.ChargedAttack:InstantiateProjectile",
                "Gameplay.GameControllers.Penitent.Abilities.LungeAttack:OnCastStart",
                "Gameplay.GameControllers.Penitent.Abilities.VerticalAttack:InstantiateExplosion",
                "Gameplay.GameControllers.Bosses.Quirce.Attack.BossAreaSummonAttack:SummonAreas",
                "Gameplay.GameControllers.Bosses.Quirce.Attack.BossAreaSummonAttack:SummonAreaOnPoint",
                "Gameplay.GameControllers.Bosses.Quirce.Attack.BossAreaSummonAttack:InstantiateArea",
                "Gameplay.GameControllers.Bosses.Quirce.Attack.BossSpawnedAreaAttack:Attack",
                "Gameplay.GameControllers.Bosses.Quirce.Attack.BossSpawnedAreaAttack:OnEnterEnding",
                "Gameplay.GameControllers.Bosses.Quirce.Attack.BossInstantProjectileAttack:DrawAfterDamageArea",
                "Gameplay.GameControllers.Bosses.Quirce.Attack.BossInstantProjectileAttack:DrawCompleteBeam",
                "Gameplay.GameControllers.Bosses.Quirce.Attack.BossInstantProjectileAttack:DamageArea",
                "Framework.Inventory.ZambraTearsHarvestEffect:OnApplyEffect",
                "Gameplay.GameControllers.Penitent.Prayers.ZambraTearsHarvestPrayer:InstantiateEffect",
                "AlliedCherubPrayer:InstantiateCherubs",
                "ShieldSystemPrayer:InstantiateShield"
            })
            {
                var separator = entry.LastIndexOf(':');
                var type = AccessTools.TypeByName(entry.Substring(0, separator));
                if (type == null)
                    continue;
                string name = entry.Substring(separator + 1);
                foreach (var method in AccessTools.GetDeclaredMethods(type))
                    if (method.Name == name)
                        yield return method;
            }

            // The other Shoot overloads delegate to this one before configuring the projectile.
            yield return AccessTools.DeclaredMethod(typeof(BossStraightProjectileAttack), "Shoot", new[] { typeof(Vector2) });
        }

        private static void Prefix(object __instance, MethodBase __originalMethod, object[] __args, out EffectScope __state)
        {
            bool own = CanSend && (IsLocalSkill(__instance) || __instance is PrayerUseVfx ||
                (__instance is ZambraTearsHarvestEffect zambra &&
                 GetZambraPrayer?.Invoke(zambra, null) is UnityEngine.Object prayer && prayer != null) ||
                (__originalMethod.DeclaringType?.Name == "HighWillsRespawnBehaviour" && __args[0] is Animator animator &&
                 animator == Core.Logic?.Penitent?.Animator) ||
                (__instance is MiriamPortalPrayerAttackState state && OwnsEffect(
                    (AccessTools.Field(state.GetType(), "_miriamPortalPrayer")?.GetValue(state) as MiriamPortalPrayer)?.gameObject)) ||
                (__originalMethod.DeclaringType?.Name == "PR202TeleportBehaviour" &&
                 AccessTools.Field(__instance.GetType(), "_penitent")?.GetValue(__instance) is Penitent caster &&
                 caster != null && caster == Core.Logic?.Penitent));
            __state = EnterEffect(own, __instance as Component, impact: __originalMethod.Name == "DamageArea");
        }

        private static void Finalizer(EffectScope __state) => ExitEffect(__state);
    }

    private struct EffectScope
    {
        internal bool Entered;
        internal bool Impact;
        internal Transform Previous;
    }

    private static EffectScope EnterEffect(bool ownsEffect, Component source, bool impact = false)
    {
        if (!ownsEffect)
            return default;
        var previous = _effectSource;
        if (source != null)
            _effectSource = source.transform;
        _scope++;
        if (impact)
            _impactScope++;
        return new EffectScope { Entered = true, Impact = impact, Previous = previous };
    }

    private static void ExitEffect(EffectScope scope)
    {
        if (scope.Entered)
        {
            _scope--;
            if (scope.Impact)
                _impactScope--;
            _effectSource = scope.Previous;
        }
    }

    [HarmonyPatch]
    private static class NativeWeaponImpact
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(Weapon), "AttackDamageableEntities");
            foreach (var type in AccessTools.GetTypesFromAssembly(typeof(Weapon).Assembly))
                if (type != typeof(PenitentSword) && typeof(Weapon).IsAssignableFrom(type) && !type.ContainsGenericParameters)
                    foreach (var method in AccessTools.GetDeclaredMethods(type))
                        if (!method.IsAbstract && !method.IsStatic && !method.ContainsGenericParameters &&
                            method.GetMethodBody() != null &&
                            (method.Name == "Attack" || method.Name == "OnHit" ||
                             method.Name == "OnEnter" || method.Name == "AttackAreaOnEnter"))
                            yield return method;
        }

        private static void Prefix(Weapon __instance, out EffectScope __state)
        {
            var penitent = Core.Logic?.Penitent;
            bool own = CanSend && penitent != null && __instance is not PenitentSword &&
                (__instance.WeaponOwner == penitent || IsLocalAttackEffect(__instance.gameObject));
            __state = EnterEffect(own, __instance, impact: true);
        }

        private static void Finalizer(EffectScope __state) => ExitEffect(__state);
    }

    [HarmonyPatch(typeof(EnemyDamageArea), nameof(EnemyDamageArea.TakeDamage))]
    private static class DirectSkillImpact
    {
        private static void Prefix(EnemyDamageArea __instance, Hit __0, out EffectScope __state)
        {
            var penitent = Core.Logic?.Penitent;
            var source = __0.AttackingEntity;
            bool own = CanSend && penitent != null && source != null &&
                (IsLocalAttackEffect(source) ||
                 (InNativeSkill && source.GetComponentInParent<Penitent>() == penitent));
            __state = EnterEffect(own, __instance, impact: true);
        }

        private static void Finalizer(EffectScope __state) => ExitEffect(__state);
    }

    [HarmonyPatch]
    private static class NativeEffectUpdate
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (var type in AccessTools.GetTypesFromAssembly(typeof(Trait).Assembly))
            {
                if (type.ContainsGenericParameters || !typeof(MonoBehaviour).IsAssignableFrom(type) ||
                    (type != typeof(Trait) && type != typeof(Entity) && type != typeof(Ability) &&
                     !typeof(PoolObject).IsAssignableFrom(type) &&
                     !typeof(Weapon).IsAssignableFrom(type) &&
                     type.Namespace?.StartsWith("Gameplay.GameControllers.Effects.", StringComparison.Ordinal) != true))
                    continue;

                foreach (var method in AccessTools.GetDeclaredMethods(type))
                {
                    if (method.IsAbstract || method.IsStatic || method.GetMethodBody() == null)
                        continue;
                    var parameters = method.GetParameters();
                    // Weapon.FixedUpdate only calls the empty OnFixedUpdate in this game.
                    if (type == typeof(Weapon) && method.Name == "FixedUpdate")
                        continue;
                    if ((parameters.Length == 0 &&
                         (method.Name == "Update" || method.Name == "FixedUpdate" || method.Name == "LateUpdate")) ||
                        (parameters.Length == 1 &&
                         ((method.Name == "OnTriggerEnter2D" && parameters[0].ParameterType == typeof(Collider2D)) ||
                          (method.Name == "OnCollisionEnter2D" && parameters[0].ParameterType == typeof(Collision2D)))))
                        yield return method;
                }
            }
        }

        private static void Prefix(Component __instance, out EffectScope __state)
        {
            __state = default;
            // An empty registry cannot own a pooled effect. Abilities can
            // start a new cast even before their first visual exists.
            if ((SkillObjects.Count == 0 && __instance is not Ability) || !CanSend)
                return;
            bool owned = SkillObjects.Count > 0 && IsLocalAttackEffect(__instance.gameObject);
            bool casting = __instance is Ability ability &&
                (ability is PrayerUse || ability is RangeAttack || ability is ChargedAttack ||
                    ability is LungeAttack || ability is VerticalAttack) &&
                ability.Casting && ability.EntityOwner == Core.Logic?.Penitent;
            __state = EnterEffect(owned || casting, __instance);
        }

        private static void Finalizer(EffectScope __state) => ExitEffect(__state);
    }

    [HarmonyPatch]
    private static class NativeCoroutineStep
    {
        // Keep Unity's own coroutine and cancellation handles while restoring the skill's origin on each step.
        private sealed class Execution
        {
            internal MonoBehaviour Host;
            internal Component Source;
            internal Enemy EnemyOwner;
            internal Transform EnemyEmitter;
            internal bool SkillImpact;
            internal float Expires;
        }

        private const int MaxCoroutines = 256;
        private static readonly Dictionary<IEnumerator, Execution> Active = new();
        private static readonly List<IEnumerator> Expired = new();
        private static float _nextPrune;

        private static MethodBase TargetMethod() =>
            AccessTools.Method(typeof(MonoBehaviour).Assembly.GetType("UnityEngine.SetupCoroutine"), "InvokeMoveNext",
                new[] { typeof(IEnumerator), typeof(IntPtr) });

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var moveNext = AccessTools.Method(typeof(IEnumerator), nameof(IEnumerator.MoveNext));
            var step = AccessTools.DeclaredMethod(typeof(NativeCoroutineStep), nameof(MoveNext));
            foreach (var instruction in instructions)
            {
                if (instruction.Calls(moveNext))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = step;
                }
                yield return instruction;
            }
        }

        internal static void Remember(MonoBehaviour host, IEnumerator routine)
        {
            if (routine == null || Active.Count >= MaxCoroutines)
                return;
            var enemy = EnemyNativeEffects.Owner;
            bool skill = InNativeSkill || (enemy == null && CanSend && host != null && IsLocalAttackEffect(host.gameObject));
            if (!skill && enemy == null && EnemySync.CanShareAudio)
                enemy = EnemyNativeEffects.FindOwner(host);
            if (skill || enemy != null)
                Active[routine] = new Execution
                {
                    Host = host, Source = _effectSource,
                    EnemyOwner = skill ? null : enemy, EnemyEmitter = EnemyNativeEffects.Emitter ?? host?.transform,
                    SkillImpact = skill && _impactScope > 0, Expires = Time.unscaledTime + 120f
                };
        }

        internal static void Forget(IEnumerator routine)
        {
            if (routine != null && Active.Count != 0)
                Active.Remove(routine);
        }

        private static bool MoveNext(IEnumerator routine)
        {
            if (Active.Count == 0 || !Active.TryGetValue(routine, out var execution) || !CanSend)
                return routine.MoveNext();

            var enemyScope = EnemyNativeEffects.Enter(execution.EnemyOwner, execution.EnemyEmitter);
            var scope = EnterEffect(ReferenceEquals(execution.EnemyOwner, null),
                execution.Source != null ? execution.Source : execution.Host, impact: execution.SkillImpact);
            bool continues = false;
            try
            {
                continues = routine.MoveNext();
                if (continues && Active.TryGetValue(routine, out var registered) && registered == execution)
                {
                    execution.Expires = Time.unscaledTime + 120f;
                    if (Active.Count < MaxCoroutines && routine.Current is IEnumerator child)
                        Active[child] = execution;
                }
                return continues;
            }
            finally
            {
                if (!continues)
                    Active.Remove(routine);
                ExitEffect(scope);
                EnemyNativeEffects.Exit(enemyScope);
            }
        }

        internal static void Prune()
        {
            float now = Time.unscaledTime;
            if (Active.Count == 0 || now < _nextPrune)
                return;
            _nextPrune = now + 1f;
            foreach (var pair in Active)
                if (pair.Value.Host == null || !pair.Value.Host.gameObject.activeInHierarchy || now >= pair.Value.Expires)
                    Expired.Add(pair.Key);
            foreach (var routine in Expired)
                Active.Remove(routine);
            Expired.Clear();
        }

        internal static void Clear()
        {
            Active.Clear();
            Expired.Clear();
            _nextPrune = 0f;
        }
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(MonoBehaviour), nameof(MonoBehaviour.StartCoroutine), new[] { typeof(IEnumerator) })]
    private static void RememberNativeCoroutine(MonoBehaviour __instance, IEnumerator __0) =>
        NativeCoroutineStep.Remember(__instance, __0);

    [HarmonyPrefix]
    [HarmonyPatch(typeof(MonoBehaviour), nameof(MonoBehaviour.StopCoroutine), new[] { typeof(IEnumerator) })]
    private static void ForgetNativeCoroutine(IEnumerator __0) => NativeCoroutineStep.Forget(__0);

    private static bool IsLocalSkill(object source)
    {
        var penitent = Core.Logic?.Penitent;
        if (penitent == null)
            return false;
        if (source is BossAreaSummonAttack pillar && MiriamPillars.Contains(pillar))
            return true;
        if (source is PenitentCancelEffect cancel && cancel == penitent.CancelEffect)
            return true;
        if (source is Trait trait && trait.EntityOwner != null)
            return trait.EntityOwner == penitent || IsLocalAttackEffect(trait.EntityOwner.gameObject) ||
                IsLocalAttackEffect(trait.gameObject);
        if (source is Ability ability)
            return ability.EntityOwner == penitent;
        if (source is not Component component)
            return false;
        for (Transform node = component.transform; node != null; node = node.parent)
            if (node == penitent.transform || SkillObjects.Contains(node.gameObject))
                return true;
        return false;
    }

    [HarmonyPatch(typeof(PoolManager), "CreatePool", new[] { typeof(GameObject), typeof(int) })]
    private static class IgnorePoolPrewarm
    {
        private static void Prefix(out bool __state)
        {
            __state = _scope > 0 || EnemyNativeEffects.Owner != null;
            if (__state)
                _creatingPool++;
        }

        private static void Finalizer(bool __state)
        {
            if (__state)
                _creatingPool--;
        }
    }

    [HarmonyPatch(typeof(PoolManager.ObjectInstance), "Reuse", new[] { typeof(Vector3), typeof(Quaternion) })]
    private static class NativePoolReuse
    {
        private static void Prefix(PoolManager.ObjectInstance __instance, out EffectScope __state)
        {
            var effect = __instance.GameObject;
            __state = default;
            if (effect == null)
                return;
            UniversalProjectileSync.RetireNativeEffect(effect);
            EnemyNativeEffects.Retire(effect);
            RetireEffect(effect);
            if (InNativeSkill)
            {
                SkillObjects.Add(effect);
                __state = EnterEffect(true, effect.transform);
            }
        }

        private static void Finalizer(EffectScope __state) => ExitEffect(__state);
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(PoolManager), "ReuseObject", new[] { typeof(GameObject), typeof(Vector3), typeof(Quaternion), typeof(bool), typeof(int) })]
    private static void OnNativeEffectSpawned(GameObject __0, PoolManager.ObjectInstance __result)
    {
        var effect = __result?.GameObject;
        if (effect == null || NativeDefenseScope.RelaySpawn(__0, effect))
            return;
        if (!InNativeSkill)
        {
            if (_creatingPool == 0)
                EnemyNativeEffects.Observe(effect, __0);
            return;
        }
        if (effect.GetComponentInChildren<TearHarvestEffect>(true) != null)
            return;
        Observe(effect, __0);
        var bloodProjectile = effect.GetComponentInChildren<RangeAttackProjectile>(true);
        if (bloodProjectile != null && !PenitentAbilityAudio.IsLocalBloodProjectile(bloodProjectile))
            PenitentAbilityAudio.ObserveBloodProjectile(bloodProjectile);
        foreach (var weapon in effect.GetComponentsInChildren<ProjectileWeapon>(true))
            PenitentAbilityAudio.ObserveWeaponProjectile(weapon);
    }

    [HarmonyPatch]
    private static class NativeDirectInstantiation
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (var method in AccessTools.GetDeclaredMethods(typeof(UnityEngine.Object)))
                if (method.Name == "Instantiate" && !method.IsGenericMethod)
                    yield return method;
        }

        private static void Postfix(UnityEngine.Object __0, UnityEngine.Object __result)
        {
            var effect = __result as GameObject ?? (__result as Component)?.gameObject;
            var prefab = __0 as GameObject ?? (__0 as Component)?.gameObject;
            if (!ReferenceEquals(prefab, null) && ReferenceEquals(prefab, EnemyExecutionSync.SpawningPrefab))
                return;
            if (InNativeSkill)
                Observe(effect, prefab);
            else if (_creatingPool == 0)
                EnemyNativeEffects.Observe(effect, prefab);
        }
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(BossInstantProjectileAttack), "InstantiateObject")]
    private static void OnBeamPartSpawned(BossInstantProjectileAttack __instance, GameObject __result)
    {
        if (CanSend && IsLocalSkill(__instance))
            Observe(__result);
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(PrayerGhostGuardian), "InstantiateGuardian")]
    private static void OnGuardianSpawned(GameObject ___GhostGuardianInstantiation)
    {
        if (CanSend)
            Observe(___GhostGuardianInstantiation);
    }

    internal static bool OwnsEffect(GameObject instance) => instance != null && SkillObjects.Contains(instance);

    internal static bool IsLocalAttackEffect(GameObject source)
    {
        for (Transform parent = source != null ? source.transform : null; parent != null; parent = parent.parent)
            if (SkillObjects.Contains(parent.gameObject))
                return true;
        return false;
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(LungeAttack), "PlayLungeAnimByLevelReached")]
    private static void TrackNativeLungeSlash(LungeAttack __instance)
    {
        if (!CanSend || !IsLocalSkill(__instance) ||
            Core.Logic?.Penitent?.PenitentAttack?.CurrentPenitentWeapon is not PenitentSword sword)
            return;
        var slash = sword.SlashAnimator?.SpriteRenderer;
        if (slash == null)
            return;
        _activeLungeSlash = slash.gameObject;
        Observe(_activeLungeSlash);
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(LungeAttack), "OnCastEnd")]
    private static void EndNativeLungeSlash(LungeAttack __instance)
    {
        if (_activeLungeSlash == null || !IsLocalSkill(__instance))
            return;
        RetireEffect(_activeLungeSlash);
        _activeLungeSlash = null;
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(GhostTrailGenerator), "FadeTrailPart")]
    private static void OnNativeTrail(GhostTrailGenerator __instance, SpriteRenderer __0)
    {
        if (!CanSend || __0 == null || __0.sprite == null || !__0.enabled)
            return;

        Color tint = __0.color;
        tint.a = Mathf.Clamp01(__instance.InitialGhostTrailAlpha);
        if (!(tint.a > 0f) || !(__instance.AlphaStep > 0f))
            return;

        if (!IsLocalSkill(__instance))
        {
            if (SierpesSync.IsSharedOrbTrail(__instance))
                SierpesSync.SendTrail(__instance, __0, tint.a, __instance.AlphaStep);
            else
                UniversalProjectileSync.ObserveProjectileTrail(__instance, __0, tint.a, __instance.AlphaStep);
            return;
        }

        string route = TrailRoute + Mathf.Clamp(__instance.AlphaStep, 0.001f, 1f)
            .ToString("0.####", CultureInfo.InvariantCulture) + "/";
        string sample = VisualSample(__0, ++_nextId, tint, route);
        if (Core.Logic?.Penitent is Penitent penitent)
            sample = AttachTrailOrigin(sample, route.Length - 1, penitent.transform.position);
        Send(sample);
#if COOP_DEBUG_TOOLS
        Color32 rgb = tint;
        uint key = (uint)rgb.r << 16 | (uint)rgb.g << 8 | rgb.b;
        if (LoggedTrailCapture.Add(key))
            Blasphemous.ModdingAPI.ModLog.Info($"[CoopDiag][Trail] Captured native trail {key:X6} {DescribeTrail(__0)}");
#endif
    }

    private static string AttachTrailOrigin(string sample, int separator, Vector2 origin)
    {
        string anchor = string.Format(CultureInfo.InvariantCulture, ",{0:0.###},{1:0.###}", origin.x, origin.y);
        // Preserve the sprite and native material when the packet has room only for the original trail fields.
        return Prefix.Length + sample.Length + anchor.Length <= byte.MaxValue ? sample.Insert(separator, anchor) : sample;
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(MiriamPortalPrayerBehaviour), "CheckAndSpawnLandingVfx")]
    private static void TrackMiriamPillars(MiriamPortalPrayer ___MiriamPortal, BossAreaSummonAttack ___Pillar)
    {
        if (CanSend && ___MiriamPortal != null && OwnsEffect(___MiriamPortal.gameObject) && ___Pillar != null)
            MiriamPillars.Add(___Pillar);
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(PrayerMiriam), "InstantiatePortal")]
    private static void OnPortalSpawned(GameObject ___PortalInstantiation)
    {
        if (CanSend)
            Observe(___PortalInstantiation);
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(Tools.Items.PenitentGuardianEffect), "InstantiateGuardian")]
    private static void OnProtectionSpawned(Penitent ____owner, GameObject ____penitentGuardian)
    {
        if (CanSend && ____owner == Core.Logic?.Penitent)
            Observe(____penitentGuardian);
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(ZambraTearsHarvestPrayer), "InstantiateEffect")]
    private static void OnZambraSpawned(ZambraTearsHarvestPrayer __instance, GameObject ___zambraEffect)
    {
        var penitent = Core.Logic?.Penitent;
        if (penitent == null || __instance.GetComponentInParent<Penitent>() != penitent)
            return;

        PenitentZambraSync.Track(___zambraEffect);
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(ZambraTearsHarvestPrayer), "DisposeEffect")]
    private static void OnZambraEnded(GameObject ___zambraEffect) => PenitentZambraSync.Retire(___zambraEffect);

    private static void Observe(GameObject effect, GameObject prefab = null)
    {
        if (effect == null || effect.GetComponent<BlobShadow>() != null)
            return;
        SkillObjects.Add(effect);
        PenitentParticleSync.Observe(effect, prefab, immediate: InNativeSkillImpact);
        if (Native.ContainsKey(effect) || ObservedRenderers.Count >= Limit)
            return;
        var frames = new List<NativeFrame>();
        var renderers = effect.GetComponentsInChildren<SpriteRenderer>(true);
        foreach (var renderer in renderers)
        {
            if (frames.Count >= 24 || ObservedRenderers.Count >= Limit)
                break;
            if (renderer.GetComponentInParent<BlobShadow>() == null && ObservedRenderers.Add(renderer))
                frames.Add(new NativeFrame
                {
                    Id = ++_nextId, Renderer = renderer,
                });
        }
        if (frames.Count > 0)
        {
            Native.Add(effect, frames);
            _nextUpdate = 0f;
            if (InNativeSkillImpact)
                foreach (var frame in frames)
                    Sample(frame);
        }
    }

    private static void RetireEffect(GameObject effect)
    {
        if (!SkillObjects.Remove(effect))
            return;
        PenitentParticleSync.Retire(effect);
        if (effect != null && effect.GetComponentInChildren<RangeAttackProjectile>(true) is RangeAttackProjectile blood)
            PenitentAbilityAudio.RetireBloodProjectile(blood);
        if (Native.TryGetValue(effect, out var frames))
        {
            Stop(frames);
            foreach (var frame in frames)
                ObservedRenderers.Remove(frame.Renderer);
            Native.Remove(effect);
        }
    }

    private static void Stop(List<NativeFrame> frames)
    {
        foreach (var frame in frames)
            if (frame.LastSample != null)
                Send("end/" + frame.Id.ToString(CultureInfo.InvariantCulture));
    }

    internal static void ClearRoom()
    {
        Native.Clear();
        SkillObjects.Clear();
        ObservedRenderers.Clear();
        PenitentZambraSync.ClearRoom();
#if COOP_DEBUG_TOOLS
        LoggedTrailCapture.Clear();
#endif
        _activeLungeSlash = null;
        MiriamPillars.Clear();
        VfxSpriteIndex.Clear();
        Materials.Clear();
        NativeCoroutineStep.Clear();
        Retired.Clear();
        _nextUpdate = 0f;
        _nextSpriteLookup = 0f;
        _nextMaterialLookup = 0f;
    }

    internal static void UpdateLocal()
    {
        if (!CanSend)
            return;
        NativeCoroutineStep.Prune();
        PenitentZambraSync.UpdateLocal();
        if (SkillObjects.Count == 0 || Time.unscaledTime < _nextUpdate)
            return;
        _nextUpdate = Time.unscaledTime + 0.033f;

        foreach (var effect in SkillObjects)
            if (effect == null || !effect.activeInHierarchy)
                Retired.Add(effect);
        foreach (var effect in Retired)
            RetireEffect(effect);
        Retired.Clear();

        foreach (var effect in Native)
            foreach (var frame in effect.Value)
                Sample(frame);
    }

    private static void Sample(NativeFrame frame)
    {
        var renderer = frame.Renderer;
        if (renderer == null || !renderer.gameObject.activeInHierarchy || !renderer.enabled ||
            renderer.sprite == null || renderer.color.a <= 0f)
        {
            if (frame.LastSample != null)
                Send("end/" + frame.Id.ToString(CultureInfo.InvariantCulture));
            frame.LastSample = null;
            return;
        }

        string sample = VisualSample(renderer, frame.Id, renderer.color);
        if (sample == frame.LastSample && Time.unscaledTime < frame.Refresh)
            return;
        frame.LastSample = sample;
        frame.Refresh = Time.unscaledTime + 0.2f;
        Send(sample);
    }

    private static string VisualSample(SpriteRenderer renderer, int id, Color32 tint, string route = "",
        int? prefixLength = null)
    {
        var transform = renderer.transform;
        Vector3 point = transform.position, scale = transform.lossyScale;
        uint rgba = (uint)tint.r << 24 | (uint)tint.g << 16 | (uint)tint.b << 8 | tint.a;
        string sprite = EncodeAsset(renderer.sprite.name);
        string sample = route + string.Format(CultureInfo.InvariantCulture,
            "{0}/{1:0.###}/{2:0.###}/{3:0.###}/{4:0.##}/{5:0.###}/{6:0.###}/{7}/{8}/{9}/{10}/{11:X8}/{12}",
            id, point.x, point.y, point.z, transform.eulerAngles.z, scale.x, scale.y,
            renderer.flipX ? 1 : 0, renderer.flipY ? 1 : 0, renderer.sortingLayerID, renderer.sortingOrder, rgba, sprite);
        var material = renderer.sharedMaterial;
        if (material != null && material.shader != null)
        {
            string asset = EncodeAsset(MaterialKey(material));
            if ((prefixLength ?? Prefix.Length) + sample.Length + asset.Length < byte.MaxValue)
                sample += "/" + asset;
        }
        return sample;
    }

    internal static void Send(string state)
    {
        if (CanSend)
            Main.Multiplayer.NetworkManager.SendPlayerAudio(Prefix + state);
    }

    internal static void Receive(OtherPlayerScript player, string message)
    {
        if (message.StartsWith(PenitentZambraSync.Prefix, StringComparison.Ordinal))
        {
            PenitentZambraSync.Receive(player, message);
            return;
        }

        var replica = player.GetComponent<PenitentSkillVisualSync>();
        string payload = message.Substring(Prefix.Length);
        float trailFade = 0f;
        Vector2? trailOrigin = null;
        if (payload.StartsWith(TrailRoute, StringComparison.Ordinal) &&
            !ReadTrailRoute(ref payload, out trailFade, out trailOrigin))
            return;
        bool followsPenitent = payload.StartsWith("follow/", StringComparison.Ordinal);
        string[] fields = (followsPenitent ? payload.Substring("follow/".Length) : payload).Split('/');
        if (fields.Length == 2 && fields[0] == "end" && int.TryParse(fields[1], out int ended))
        {
            replica?.Remove(ended);
            return;
        }
        if (fields.Length != 13 && fields.Length != 14)
            return;
        if (replica == null)
            replica = player.gameObject.AddComponent<PenitentSkillVisualSync>();
        if (trailFade > 0f)
            replica.QueueTrail(player, fields, trailFade, trailOrigin);
        else
            replica.Apply(player, fields, followsPenitent);
    }

    internal static string BuildWorldTrail(SpriteRenderer renderer, float alpha, float fade, int envelopeLength)
    {
        Color tint = renderer.color;
        tint.a = alpha;
        string route = TrailRoute + Mathf.Clamp(fade, 0.001f, 1f).ToString("0.####", CultureInfo.InvariantCulture) + "/";
        return VisualSample(renderer, ++_nextId, tint, route, envelopeLength);
    }

    internal static void ReceiveWorldTrail(Component owner, string payload, float delay)
    {
        if (!ReadTrailRoute(ref payload, out float fade, out _))
            return;
        string[] fields = payload.Split('/');
        if (fields.Length != 13 && fields.Length != 14)
            return;

        var replica = owner.GetComponent<PenitentSkillVisualSync>() ?? owner.gameObject.AddComponent<PenitentSkillVisualSync>();
        if (replica._remote.Count + replica._pendingWorldTrails.Count >= Limit)
            return;

        replica._pendingWorldTrails.Enqueue(new PendingTrail
        {
            Fields = fields,
            Fade = fade,
            ReceivedAt = Time.unscaledTime,
            Deadline = Time.unscaledTime + delay
        });
    }

    internal static void ClearWorldTrail(Component owner)
    {
        var replica = owner.GetComponent<PenitentSkillVisualSync>();
        if (replica != null)
        {
            replica.enabled = false;
            Destroy(replica);
        }
    }

    private static bool ReadTrailRoute(ref string payload, out float fade, out Vector2? origin)
    {
        fade = 0f;
        origin = null;
        int end = payload.IndexOf('/', TrailRoute.Length);
        if (end <= TrailRoute.Length)
            return false;

        string[] route = payload.Substring(TrailRoute.Length, end - TrailRoute.Length).Split(',');
        if (!InteractableSoundSync.TryNumber(route[0], out fade) || fade < 0.001f || fade > 1f)
            return false;
        if (route.Length != 1)
        {
            if (route.Length != 3 ||
                !InteractableSoundSync.TryNumber(route[1], out float x) ||
                !InteractableSoundSync.TryNumber(route[2], out float y))
                return false;
            origin = new Vector2(x, y);
        }
        payload = payload.Substring(end + 1);
        return true;
    }

    private void QueueTrail(OtherPlayerScript player, string[] fields, float fade, Vector2? origin)
    {
        if (_remote.Count + _pendingTrails.Count >= Limit)
            return;
        float now = Time.unscaledTime;
        int epoch = player.TrailPositionEpoch;
        if (_trailPlayer != player || _previousTrailPosition == null || _trailPositionEpoch != epoch)
        {
            _trailPlayer = player;
            _previousTrailPosition = (Vector2)player.VisualRoot.position;
            _trailPositionEpoch = epoch;
        }
        _pendingTrails.Enqueue(new PendingTrail
        {
            Fields = fields,
            Origin = origin,
            Fade = fade,
            ReceivedAt = now,
            Deadline = now + player.VisualPositionBlendDuration(now),
            PositionEpoch = epoch
        });
    }

    private void PresentTrails(float now)
    {
        if (_trailPlayer == null)
            return;

        int epoch = _trailPlayer.TrailPositionEpoch;
        Vector2 position = _pendingTrails.Count != 0
            ? _trailPlayer.ReadTrailDisplayPosition(now) : (Vector2)_trailPlayer.VisualRoot.position;
        Vector2 previous = epoch == _trailPositionEpoch ? _previousTrailPosition ?? position : position;
        _previousTrailPosition = position;
        _trailPositionEpoch = epoch;

        while (_pendingTrails.Count != 0)
        {
            var trail = _pendingTrails.Peek();
            if (trail.PositionEpoch != epoch)
            {
                _pendingTrails.Dequeue();
                continue;
            }
            if (now < trail.Deadline &&
                (!trail.Origin.HasValue || !ReachedTrailOrigin(trail.Origin.Value, previous, position)))
                break;

            _pendingTrails.Dequeue();
            Apply(_trailPlayer, trail.Fields, followsPenitent: false, trailFade: trail.Fade,
                trailWait: now - trail.ReceivedAt);
        }
    }

    private static bool ReachedTrailOrigin(Vector2 origin, Vector2 previous, Vector2 current)
    {
        Vector2 step = current - previous;
        float lengthSquared = step.sqrMagnitude;
        Vector2 nearest = lengthSquared > 0f
            ? previous + step * Mathf.Clamp01(Vector2.Dot(origin - previous, step) / lengthSquared)
            : current;
        return (origin - nearest).sqrMagnitude <= TrailPositionTolerance * TrailPositionTolerance;
    }

    private void Apply(OtherPlayerScript player, string[] values, bool followsPenitent, float trailFade = 0f,
        float trailWait = 0f)
    {
        if (!int.TryParse(values[0], out int id) ||
            !InteractableSoundSync.TryNumber(values[1], out float x) ||
            !InteractableSoundSync.TryNumber(values[2], out float y) ||
            !InteractableSoundSync.TryNumber(values[3], out float z) ||
            !InteractableSoundSync.TryNumber(values[4], out float rotation) ||
            !InteractableSoundSync.TryNumber(values[5], out float scaleX) ||
            !InteractableSoundSync.TryNumber(values[6], out float scaleY) ||
            !int.TryParse(values[9], out int layer) || !int.TryParse(values[10], out int order) ||
            !uint.TryParse(values[11], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgba))
            return;

        bool trail = trailFade > 0f;
        var sprite = VfxSpriteIndex.ResolveEncoded(values[12], ref _nextSpriteLookup, 0.4f);
        if (sprite == null && trail && player != null)
            sprite = player.CharacterRenderer?.sprite;
        if (sprite == null)
            return;

        if (!_remote.TryGetValue(id, out var frame))
        {
            if (_remote.Count >= Limit)
                return;
            var visual = new GameObject(trail ? "Remote Trail" : "Remote Penitent Skill");
            if (trail)
                visual.layer = player?.CharacterRenderer != null ? player.CharacterRenderer.gameObject.layer : gameObject.layer;
            else
                visual.transform.SetParent(followsPenitent ? player.VisualRoot : transform, false);
            var newRenderer = visual.AddComponent<SpriteRenderer>();
            frame = new RemoteFrame
            {
                Renderer = newRenderer,
                Smoother = trail ? null : visual.AddComponent<RemoteTransformSmoother>(),
                DefaultMaterial = newRenderer.sharedMaterial,
                FollowsPenitent = followsPenitent,
                TrailFade = trailFade,
                TrailFrame = Time.frameCount
            };
            _remote.Add(id, frame);
        }

        var renderer = frame.Renderer;
        // The positional buffer delays presentation, so its wait must not consume trail lifetime.
        frame.Expires = Time.unscaledTime + (trail ? TrailTimeout : Timeout);
        Vector3 point = new Vector3(x, y, z), scale = new Vector3(scaleX, scaleY, 1f);
        Quaternion facing = Quaternion.Euler(0f, 0f, rotation);
        if (trail)
        {
            renderer.transform.position = point;
            renderer.transform.rotation = facing;
            renderer.transform.localScale = scale;
        }
        else
            frame.Smoother.SetSnapshotTarget(point, facing, scale, frame.FollowsPenitent,
                sampleInterval: 0.033f, interpolationDelay: RemoteTransformSmoother.MaxInterpolationDelay, snapDistance: 12f);
        renderer.sprite = sprite;
        var material = values.Length == 14 ? FindAsset(values[13], Materials, ref _nextMaterialLookup, MaterialKey) : null;
        renderer.sharedMaterial = trail && player != null
            ? GetTrailMaterial(material ?? frame.DefaultMaterial, player.SkinTexture)
            : material ?? frame.DefaultMaterial;
        renderer.flipX = values[7] == "1";
        renderer.flipY = values[8] == "1";
        Color color = new Color32((byte)(rgba >> 24), (byte)(rgba >> 16), (byte)(rgba >> 8), (byte)rgba);
        renderer.color = color;
        renderer.sortingLayerID = layer;
        renderer.sortingOrder = order;
#if COOP_DEBUG_TOOLS
        if (trail && loggedTrailReplay.Add(rgba >> 8))
            Blasphemous.ModdingAPI.ModLog.Info($"[CoopDiag][Trail] Replayed trail {rgba >> 8:X6} from {player?.PlayerName ?? gameObject.name} wait={trailWait * 1000f:0}ms {DescribeTrail(renderer)}");
#endif
    }

    private Material GetTrailMaterial(Material template, Texture2D palette)
    {
        if (template == null || palette == null || !template.HasProperty(TrailPalette))
            return template;

        // Match ColorPaletteSwapper: set the palette on the material so the renderer
        // can still bind the sprite atlas and its separate alpha texture.
        if (!_trailMaterials.TryGetValue(template, out var material) || material == null)
        {
            material = new Material(template) { name = "Co-op trail palette" };
            _trailMaterials[template] = material;
        }
        if (material.GetTexture(TrailPalette) != palette)
            material.SetTexture(TrailPalette, palette);
        return material;
    }

#if COOP_DEBUG_TOOLS
    private static string DescribeTrail(SpriteRenderer renderer)
    {
        var sprite = renderer.sprite;
        return $"sprite={sprite.name} atlas={sprite.texture?.name} splitAlpha={sprite.associatedAlphaSplitTexture != null} " +
            $"shader={renderer.sharedMaterial?.shader?.name}";
    }
#endif

    private static string EncodeAsset(string value) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(value)).Replace('/', '_');

    private static string MaterialKey(Material material)
    {
        const string instance = " (Instance)";
        string name = material.name;
        if (name.EndsWith(instance, StringComparison.Ordinal))
            name = name.Substring(0, name.Length - instance.Length);
        return name + "\n" + (material.shader != null ? material.shader.name : string.Empty);
    }

    private static T FindAsset<T>(string encoded, Dictionary<string, T> assets, ref float nextLookup, Func<T, string> key)
        where T : UnityEngine.Object
    {
        string name;
        try { name = Encoding.UTF8.GetString(Convert.FromBase64String(encoded.Replace('_', '/'))); }
        catch (FormatException) { return null; }
        if (assets.TryGetValue(name, out var asset) && asset != null)
            return asset;
        if (Time.unscaledTime < nextLookup)
            return null;

        nextLookup = Time.unscaledTime + 0.4f;
        foreach (var candidate in Resources.FindObjectsOfTypeAll<T>())
        {
            if (candidate == null)
                continue;
            string candidateKey = key(candidate);
            if (!assets.TryGetValue(candidateKey, out var cached) || cached == null)
                assets[candidateKey] = candidate;
        }
        return assets.TryGetValue(name, out asset) ? asset : null;
    }

    private void LateUpdate()
    {
        float now = Time.unscaledTime;
        PresentTrails(now);
        while (_pendingWorldTrails.Count != 0 && _pendingWorldTrails.Peek().Deadline <= now)
        {
            var trail = _pendingWorldTrails.Dequeue();
            Apply(null, trail.Fields, followsPenitent: false, trailFade: trail.Fade, trailWait: now - trail.ReceivedAt);
        }
        foreach (var frame in _remote)
        {
            var visual = frame.Value;
            if (visual.Renderer == null || now >= visual.Expires)
            {
                _expired.Add(frame.Key);
                continue;
            }
            if (visual.TrailFade > 0f && Time.frameCount > visual.TrailFrame)
            {
                Color color = visual.Renderer.color;
                color.a -= visual.TrailFade;
                if (color.a <= 0f)
                    _expired.Add(frame.Key);
                else
                    visual.Renderer.color = color;
            }
        }
        foreach (int id in _expired)
            Remove(id);
        _expired.Clear();
    }

    private void OnDisable()
    {
        _pendingTrails.Clear();
        _pendingWorldTrails.Clear();
        _trailPlayer = null;
        _previousTrailPosition = null;
        foreach (var frame in _remote.Values)
            RemoveVisual(frame);
        _remote.Clear();
        foreach (var material in _trailMaterials.Values)
            Destroy(material);
        _trailMaterials.Clear();
    }

    private void Remove(int id)
    {
        if (!_remote.TryGetValue(id, out var frame))
            return;
        RemoveVisual(frame);
        _remote.Remove(id);
    }

    private static void RemoveVisual(RemoteFrame frame)
    {
        if (frame.Renderer == null)
            return;
        frame.Renderer.enabled = false;
        Destroy(frame.Renderer.gameObject);
    }
}

