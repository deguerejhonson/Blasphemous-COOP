using System;
using System.Collections.Generic;
using System.Reflection;
using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Common;
using Framework.Managers;
using Gameplay.GameControllers.Bosses.Amanecidas;
using Gameplay.GameControllers.Bosses.BejeweledSaint;
using Gameplay.GameControllers.Bosses.BejeweledSaint.Attack;
using Gameplay.GameControllers.Bosses.BossFight;
using Gameplay.GameControllers.Bosses.Crisanta;
using Gameplay.GameControllers.Bosses.EcclesiaBros.Esdras;
using Gameplay.GameControllers.Bosses.EcclesiaBros.Perpetua;
using Gameplay.GameControllers.Bosses.Isidora;
using Gameplay.GameControllers.Bosses.PontiffGiant;
using Gameplay.GameControllers.Bosses.PontiffHusk;
using Gameplay.GameControllers.Bosses.PontiffOldman;
using Gameplay.GameControllers.Bosses.PontiffSword;
using Gameplay.GameControllers.Bosses.Quirce;
using Gameplay.GameControllers.Bosses.Quirce.AI;
using Gameplay.GameControllers.Bosses.Quirce.Attack;
using Gameplay.GameControllers.Bosses.Snake;
using Gameplay.GameControllers.Entities;
using HarmonyLib;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.BossSync;

[HarmonyPatch]
internal static class BossChoreographySync
{
    private const byte MainActor = 0;
    internal const byte PartnerActor = 1;
    private const int MaxPendingActions = 32;

    private sealed class AttackProfile
    {
        internal MethodInfo Launch;
        internal Type ActionType;
        internal bool HasOption;
    }

    private readonly struct Attack
    {
        internal readonly byte Actor;
        internal readonly int Value;
        internal readonly bool Option;
        internal readonly int Seed;
        internal readonly string Target;
        internal readonly BossAttackAim? Aim;
        internal readonly float ReceivedAt;
        internal readonly long ReceiveOrder;

        internal Attack(byte actor, int value, bool option, int seed, string target, BossAttackAim? aim)
        {
            Actor = actor;
            Value = value;
            Option = option;
            Seed = seed;
            Target = target;
            Aim = aim;
            ReceivedAt = Time.unscaledTime;
            ReceiveOrder = ++_lastReceivedAction;
        }
    }

    internal static readonly Type[] MainBossTypes =
    {
        typeof(Esdras), typeof(BejeweledSaintHead), typeof(Quirce), typeof(Crisanta), typeof(PontiffOldman),
        typeof(PontiffGiant), typeof(Isidora), typeof(Snake), typeof(PontiffHuskBoss), typeof(Amanecidas)
    };

    private static readonly Type[] Behaviours =
    {
        typeof(EsdrasBehaviour), typeof(PerpetuaBehaviour),
        typeof(QuirceBehaviour), typeof(PontiffOldmanBehaviour),
        typeof(PontiffGiantBehaviour), typeof(IsidoraBehaviour), typeof(SnakeBehaviour),
        typeof(PontiffHuskBossBehaviour), typeof(AmanecidasBehaviour)
    };

    private static readonly Dictionary<Type, AttackProfile> Profiles = new();
    private static readonly Dictionary<string, Queue<Attack>> Pending = new();
    private static long _lastReceivedAction;
    internal static long LastReceivedAction => _lastReceivedAction;
    private static readonly Dictionary<Amanecidas, AmanecidasFightSpawner.AMANECIDAS_FIGHTS> AmanecidaFights = new();
    private static readonly AccessTools.FieldRef<EsdrasBehaviour, PerpetuaFightSpawner> EsdrasSummoner =
        AccessTools.FieldRefAccess<EsdrasBehaviour, PerpetuaFightSpawner>("perpetuaSummoner");
    private static readonly AccessTools.FieldRef<PerpetuaFightSpawner, Perpetua> SummonedPerpetua =
        AccessTools.FieldRefAccess<PerpetuaFightSpawner, Perpetua>("perpetua");
    private static readonly AccessTools.FieldRef<PontiffGiantBehaviour, PontiffSwordBehaviour> GiantSword =
        AccessTools.FieldRefAccess<PontiffGiantBehaviour, PontiffSwordBehaviour>("sword");
    private static readonly AccessTools.FieldRef<QuirceSwordBehaviour, Entity> QuirceSwordOwner =
        AccessTools.FieldRefAccess<QuirceSwordBehaviour, Entity>("ownerEntity");
    private static Component _replayingActor;
    private static Component _executingHostActor;
    private static float _nextAuthorityRequest;
    private static bool _requestedAuthority;

    internal static bool Covers(Enemy boss) => boss != null && Array.IndexOf(MainBossTypes, boss.GetType()) >= 0;

    internal static string GetFightId(Entity boss, string nativeId) => boss switch
    {
        Esdras when EsdrasSync.IsRoom(Core.LevelManager?.currentLevel?.LevelName) => EsdrasSync.BossId,
        Isidora when IsidoraSync.IsRoom(Core.LevelManager?.currentLevel?.LevelName) => IsidoraSync.BossId,
        BejeweledSaintHead when MelquiadesSync.IsRoom(Core.LevelManager?.currentLevel?.LevelName) => MelquiadesSync.BossId,
        Crisanta crisanta when CrisantaSync.IsRoom(Core.LevelManager?.currentLevel?.LevelName) => CrisantaSync.GetFightId(crisanta),
        Crisanta crisanta => nativeId + (crisanta.IsCrisantaRedux ? ":redux" : ":crisanta"),
        PontiffOldman => nativeId + ":oldman",
        PontiffGiant => nativeId + ":giant",
        PontiffHuskBoss => nativeId + ":sentinel",
        Amanecidas amanecida when AmanecidaFights.TryGetValue(amanecida, out var fight) => nativeId + ":" + fight,
        _ => nativeId
    };

    [HarmonyPostfix]
    [HarmonyPatch(typeof(Amanecidas), nameof(Amanecidas.SetupFight))]
    private static void RememberAmanecida(Amanecidas __instance, AmanecidasFightSpawner.AMANECIDAS_FIGHTS __0) =>
        AmanecidaFights[__instance] = __0;

    internal static Enemy GetPartner(Enemy boss)
    {
        if (boss is Esdras esdras && esdras.Behaviour != null)
        {
            var spawner = EsdrasSummoner(esdras.Behaviour);
            return spawner != null ? SummonedPerpetua(spawner) : null;
        }
        if (boss is PontiffGiant giant && giant.Behaviour != null)
        {
            var sword = GiantSword(giant.Behaviour);
            return sword != null ? sword.PontiffSword : null;
        }
        if (boss is Isidora isidora && isidora.Behaviour != null && isidora.Behaviour.homingBonfireBehavior != null)
            return isidora.Behaviour.homingBonfireBehavior.GetComponentInParent<HomingBonfire>();
        return null;
    }

    internal readonly struct BossPart
    {
        internal readonly string Suffix;
        internal readonly Transform Transform;
        internal readonly SpriteRenderer Sprite;
        internal readonly Animator Animator;
        internal readonly Collider2D Collider;
        internal readonly bool MirrorLocalScale;

        internal BossPart(string suffix, Transform transform, SpriteRenderer sprite, Animator animator = null,
            Collider2D collider = null, bool mirrorLocalScale = false)
        {
            Suffix = suffix;
            Transform = transform;
            Sprite = sprite;
            Animator = animator;
            Collider = collider;
            MirrorLocalScale = mirrorLocalScale;
        }
    }

    internal static IEnumerable<BossPart> GetParts(Enemy boss)
    {
        if (boss is Quirce quirce && quirce.Behaviour != null && quirce.Behaviour.sword is QuirceSwordBehaviour sword &&
            sword != null)
            yield return new BossPart(":sword", sword.transform, sword.SpriteRenderer);
        if (boss is Snake snake)
        {
            if (snake.HeadLeft != null)
                yield return new BossPart(":left-head", snake.HeadLeft.transform, snake.HeadLeftSprite);
            if (snake.HeadRight != null)
                yield return new BossPart(":right-head", snake.HeadRight.transform, snake.HeadRightSprite);
            if (snake.Tail != null)
                yield return new BossPart(SierpesSync.TailPartSuffix, snake.Tail.transform, null, snake.TailAnimator);
        }
        if (boss is Isidora isidora && IsidoraSync.IsRoom(Core.LevelManager?.currentLevel?.LevelName))
        {
            var bonfire = isidora.Behaviour?.homingBonfireBehavior;
            if (bonfire != null && bonfire.HaloMaskGameObject != null)
                yield return new BossPart(":brazier-halo", bonfire.HaloMaskGameObject.transform, null, mirrorLocalScale: true);
            if (bonfire != null && bonfire.RampLight != null)
                yield return new BossPart(":brazier-light", bonfire.RampLight.transform, null, mirrorLocalScale: true);
        }
        if (boss is BejeweledSaintHead head && MelquiadesSync.IsRoom(Core.LevelManager?.currentLevel?.LevelName))
            foreach (var part in MelquiadesSync.GetParts(head))
                yield return part;
        else if (boss is BejeweledSaintHead other && other.WholeBoss != null && other.WholeBoss.transform != other.transform)
            yield return new BossPart(":skeleton", other.WholeBoss.transform, null);
    }

    internal static Entity DamageOwner(Entity source, GameObject hitObject)
    {
        var owner = hitObject != null ? UniversalProjectileSync.CurrentOwner ?? UniversalProjectileSync.GetHitOwner(hitObject) : null;
        if (owner is Enemy projectileOwner && (Covers(projectileOwner) || projectileOwner is Perpetua or PontiffSword or HomingBonfire))
            source = projectileOwner;
        source = FindPartOwner(hitObject) ?? source;
        if (source is QuirceSwordBehaviour sword && QuirceSwordOwner(sword) is Quirce quirce)
            source = quirce;
        if (source == null)
            source = EnemyNativeEffects.FindDetachedOwner(hitObject);

        if (source is Perpetua or PontiffSword or HomingBonfire)
        {
            var fight = Main.Multiplayer.BossSyncManager.FindPartnerEncounter((Enemy)source);
            if (fight?.Boss != null)
                return fight.Boss;
        }
        return source;
    }

    internal static Enemy FindPartOwner(GameObject source)
    {
        if (source == null)
            return null;
        if (PontiffSync.InCoop && PontiffEffects.AreaOwner(source) is Enemy pontiff)
            return pontiff;
        if (IsidoraSync.IsRoom(Core.LevelManager?.currentLevel?.LevelName) &&
            source.GetComponentInParent<BossSpawnedAreaAttack>()?.WeaponOwner is Isidora isidora)
            return isidora;
        if (MelquiadesSync.IsRoom(Core.LevelManager?.currentLevel?.LevelName) &&
            source.GetComponentInParent<BejeweledDivineBeam>()?.WeaponOwner is BejeweledSaintHead melquiades &&
            melquiades != null)
            return melquiades;
        var skeleton = source.GetComponentInParent<BejeweledSaintBoss>();
        if (skeleton != null && skeleton.Head != null)
            return skeleton.Head;
        var sword = source.GetComponentInParent<QuirceSwordBehaviour>();
        if (sword != null)
            return QuirceSwordOwner(sword) as Enemy;
        if (source.GetComponentInParent<SnakeBeamAttack>() is SnakeBeamAttack beam && beam != null &&
            beam.BeamAttackOwner is Snake beamOwner)
            return beamOwner;
        var segments = source.GetComponentInParent<SnakeSegmentsMovementController>();
        return segments != null && segments.SnakeBehaviour != null ? segments.SnakeBehaviour.Snake : null;
    }

    internal static bool IsAuthority(Entity source) =>
        EnemySync.HasAuthoritativeTargets && Main.Multiplayer.SteamSessionManager.IsHost && IsAttackSource(source);

    internal static bool IsReplica(Entity source) =>
        EnemySync.IsRoomSyncActive && !Main.Multiplayer.SteamSessionManager.IsHost && IsAttackSource(source);

    private static bool IsAttackSource(Entity source) =>
        source is Enemy enemy && (Covers(enemy) || enemy is Perpetua or PontiffSword or HomingBonfire) &&
        Main.Multiplayer.BossSyncManager.IsCurrentBoss(DamageOwner(enemy, null));

    internal static void ClearRoom()
    {
        Pending.Clear();
        _lastReceivedAction = 0;
        BossNativeAttackAim.ClearRoom();
        BossNativeAttackEffects.ClearRoom();
        _nextAuthorityRequest = 0f;
        _requestedAuthority = false;
        PontiffChargerSync.ClearRoom();
        var retired = new List<Amanecidas>();
        foreach (var boss in AmanecidaFights.Keys)
            if (boss == null || !boss.gameObject.scene.isLoaded)
                retired.Add(boss);
        foreach (var boss in retired)
            AmanecidaFights.Remove(boss);
    }

    internal static void RequestRoomAuthority(string scene, string bossId)
    {
        if (_requestedAuthority && (EnemySync.HasAuthoritativeTargets || Time.unscaledTime < _nextAuthorityRequest))
            return;
        _requestedAuthority = true;
        _nextAuthorityRequest = Time.unscaledTime + 1f;
        Main.Multiplayer.NetworkManager.SendBossChoreography(scene, bossId, Protocol.BossRoomAuthorityActor, 0, false);
    }

    private static BossFightManager EsdrasFight(Enemy actor) =>
        actor is Perpetua perpetva ? EsdrasSync.FindPartnerFight(perpetva) :
        actor is Esdras && EsdrasSync.FindFight() is BossFightManager fight && fight.Boss == actor ? fight : null;

    private static BossFightManager ActiveFight(Enemy actor)
    {
        if (actor == null || actor.Dead)
            return null;
        var sync = Main.Multiplayer.BossSyncManager;
        var fight = actor is Perpetua ? sync.FindPartnerEncounter(actor) : sync.FindChoreographyEncounter(actor);
        return fight?.IsFightStarted == true && !fight.Boss.Dead && !sync.IsChoreographyPresenting(fight) ? fight : null;
    }

    [HarmonyPatch]
    private static class CombatChoice
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (var type in Behaviours)
                foreach (var method in AccessTools.GetDeclaredMethods(type))
                    if (method.ReturnType == typeof(void) && method.GetParameters().Length == 0 &&
                        (method.Name == "LaunchRandomAction" || method.Name == "LaunchAutomaticAction" ||
                         method.Name == "LaunchRecoverAction" || method.Name == "LaunchTossAction"))
                        yield return method;
        }

        private static bool Prefix(Component __instance)
        {
            if (Main.Multiplayer?.NetworkManager.IsConnected != true || ReferenceEquals(__instance, _replayingActor))
                return true;
            var actor = EnemyNativeEffects.FindOwner(__instance);
            if (PontiffSync.IsBoss(actor))
                return PontiffSync.CanChooseAttack(__instance);
            return Main.Multiplayer.SteamSessionManager.IsHost || CanChooseLocalAction(actor);
        }

        private static bool CanChooseLocalAction(Enemy actor) => EsdrasFight(actor) == null && ActiveFight(actor) == null;
    }

    [HarmonyPatch]
    private static class CombatLaunch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (var type in Behaviours)
            {
                foreach (var method in AccessTools.GetDeclaredMethods(type))
                {
                    var parameters = method.GetParameters();
                    if (method.Name != "LaunchAction" || method.ReturnType != typeof(void) ||
                        (parameters.Length != 1 && parameters.Length != 2) ||
                        !parameters[0].ParameterType.IsEnum ||
                        (parameters.Length == 2 && parameters[1].ParameterType != typeof(bool)))
                        continue;

                    Profiles[type] = new AttackProfile
                    {
                        Launch = method,
                        ActionType = parameters[0].ParameterType,
                        HasOption = parameters.Length == 2
                    };
                    yield return method;
                    break;
                }
            }
        }

        private struct LaunchState
        {
            internal bool Applied;
            internal UnityEngine.Random.State Random;
            internal Component PreviousActor;
        }

        private static bool Prefix(Component __instance, object[] __args, out LaunchState __state)
        {
            __state = default;
            var multiplayer = Main.Multiplayer;
            if (multiplayer?.NetworkManager.IsConnected != true || ReferenceEquals(__instance, _replayingActor) ||
                ReferenceEquals(__instance, _executingHostActor) ||
                IsNativeLifecycleAction(__args[0]) || EnemyNativeEffects.FindOwner(__instance) is not Enemy actor)
                return true;

            string scene = Core.LevelManager?.currentLevel?.LevelName;
            var fight = ActiveFight(actor);
            if (fight == null)
                return !PontiffSync.IsBoss(actor) && EsdrasFight(actor) == null;

            if (!multiplayer.SteamSessionManager.IsHost)
                return false;

            string id = BossSyncManager.GetBossId(fight.Boss);
            var target = actor.Target;
            string targetName = target == null ? string.Empty
                : target == Core.Logic?.Penitent?.gameObject ? multiplayer.PlayerName
                : target.GetComponent<Players.OtherPlayerScript>()?.PlayerName;

            int seed = UnityEngine.Random.Range(0, int.MaxValue);
            bool option = __args.Length == 2 && (bool)__args[1];
            if (actor is Snake snake)
                seed = SierpesSync.CaptureAttack(snake, (SnakeBehaviour.SNAKE_ATTACKS)__args[0], seed, ref option);
            __state = new LaunchState
            {
                Applied = true,
                Random = UnityEngine.Random.state,
                PreviousActor = _executingHostActor
            };
            _executingHostActor = __instance;
            var aim = BossNativeAttackAim.Capture(actor, target);
            BossNativeAttackAim.Set(actor, aim);
            UnityEngine.Random.InitState(seed);
            multiplayer.NetworkManager.SendBossChoreography(scene, id, actor == fight.Boss ? MainActor : PartnerActor,
                Convert.ToInt32(__args[0]), option, seed, targetName, aim);
            return true;
        }

        private static void Finalizer(LaunchState __state)
        {
            if (!__state.Applied)
                return;
            UnityEngine.Random.state = __state.Random;
            _executingHostActor = __state.PreviousActor;
        }
    }

    internal static bool IsLaunching(Component behaviour) =>
        ReferenceEquals(behaviour, _executingHostActor) || ReferenceEquals(behaviour, _replayingActor);

    private static bool IsNativeLifecycleAction(object action)
    {
        string name = action.ToString();
        return name == "INTRO" || name == "DEATH" || name == "COMMON_Intro" || name == "COMMON_Death" ||
            name == "UNSEAL" || name == "DUMMY";
    }

    internal static void Receive(string scene, string id, byte actor, int value, bool option, int seed, string target,
        BossAttackAim? aim)
    {
        if (scene != Core.LevelManager?.currentLevel?.LevelName)
            return;
        if (actor == Protocol.BossCrisantaEndingActor)
        {
            CrisantaEndingSync.Receive(value, option);
            return;
        }
        if (actor > Protocol.BossOldmanSummonActor)
            return;
        if (!Pending.TryGetValue(id, out var queue))
            Pending.Add(id, queue = new Queue<Attack>());
        if (queue.Count == MaxPendingActions)
            queue.Dequeue();
        queue.Enqueue(new Attack(actor, value, option, seed, target, aim));
        var fight = BossSyncManager.FindFight(scene, id);
        if (fight != null)
            PlayPending(id, fight);
    }

    internal static void DiscardThroughArenaState(string id, long receiveOrder, bool arenaChanged)
    {
        if (!Pending.TryGetValue(id, out var queue))
            return;
        for (int remaining = queue.Count; remaining > 0; remaining--)
        {
            var attack = queue.Dequeue();
            if (attack.ReceiveOrder > receiveOrder ||
                (!arenaChanged && attack.Actor != Protocol.BossAmanecidaShieldActor))
                queue.Enqueue(attack);
        }
        if (queue.Count == 0)
            Pending.Remove(id);
    }

    internal static void PlayPending(string id, BossFightManager fight)
    {
        if (!Pending.TryGetValue(id, out var queue))
            return;
        if (fight.Boss.Dead || fight.Boss.CurrentLife <= 0f)
        {
            Pending.Remove(id);
            return;
        }
        if (!fight.IsFightStarted || Main.Multiplayer.BossSyncManager.IsChoreographyPresenting(fight) ||
            !AmanecidaSync.ApplyArenaState(id, fight))
            return;

        // Resolve the partner after applying the summon command on the guest.
        for (int remaining = queue.Count; remaining > 0; remaining--)
        {
            var attack = queue.Dequeue();
            if (attack.Actor == Protocol.BossAmanecidaShieldActor)
            {
                if (fight.Boss is Amanecidas amanecida)
                    ReplayShieldHit(amanecida, attack.Value);
                continue;
            }

            if (attack.Actor == Protocol.BossOldmanSummonActor)
            {
                if (fight.Boss is PontiffOldman oldman)
                    PontiffChargerSync.Replay(oldman, attack.Value, attack.Seed);
                continue;
            }

            Enemy actor = attack.Actor == MainActor ? fight.Boss : GetPartner(fight.Boss);
            if (actor == null || !actor.gameObject.activeInHierarchy)
            {
                if (Time.unscaledTime - attack.ReceivedAt < 5f)
                    queue.Enqueue(attack);
                continue;
            }
            if (actor.Dead)
                continue;
            if (attack.Actor == PartnerActor && attack.Value == EsdrasSync.SpearAtPoint &&
                actor is Perpetua perpetva && EsdrasSync.IsEncounter(fight))
                EsdrasSync.ReplaySpear(perpetva, attack.Target);
            else
                Play(actor, attack);
        }
        if (queue.Count == 0)
            Pending.Remove(id);
    }

    private static readonly MethodInfo TakeShieldDamage =
        AccessTools.DeclaredMethod(typeof(Amanecidas), "TakeShieldDamage", new[] { typeof(Hit) });
    private static readonly AccessTools.FieldRef<Amanecidas, float> ShieldLife =
        AccessTools.FieldRefAccess<Amanecidas, float>("shieldCurrentHP");

    [HarmonyPrefix]
    [HarmonyPatch(typeof(Amanecidas), "TakeShieldDamage")]
    private static void SendShieldHit(Amanecidas __instance, Hit __0)
    {
        var multiplayer = Main.Multiplayer;
        if (multiplayer?.NetworkManager.IsConnected != true || !multiplayer.SteamSessionManager.IsHost ||
            !(ShieldLife(__instance) > 0f) || !(__0.DamageAmount > 0f) || float.IsInfinity(__0.DamageAmount))
            return;
        var fight = multiplayer.BossSyncManager.FindChoreographyEncounter(__instance);
        if (fight?.IsFightStarted != true)
            return;
        string scene = Core.LevelManager.currentLevel.LevelName;
        multiplayer.NetworkManager.SendBossChoreography(scene, BossSyncManager.GetBossId(__instance),
            Protocol.BossAmanecidaShieldActor, BitConverter.ToInt32(BitConverter.GetBytes(__0.DamageAmount), 0), false);
    }

    private static void ReplayShieldHit(Amanecidas boss, int encoded)
    {
        float amount = BitConverter.ToSingle(BitConverter.GetBytes(encoded), 0);
        if (!(amount > 0f) || float.IsInfinity(amount) || ShieldLife(boss) <= 0f || Core.Logic?.Penitent == null)
            return;
        try
        {
            TakeShieldDamage.Invoke(boss, new object[]
            {
                new Hit { AttackingEntity = Core.Logic.Penitent.gameObject, DamageAmount = amount }
            });
        }
        catch (Exception exception)
        {
            ModLog.Warn($"[CoopBoss] Could not replay shield hit on {boss.name}: {exception.GetBaseException().Message}");
        }
    }

    private static void Play(Enemy actor, Attack attack)
    {
        foreach (var component in actor.GetComponents<MonoBehaviour>())
        {
            if (component == null || !Profiles.TryGetValue(component.GetType(), out var profile))
                continue;
            object action = Enum.ToObject(profile.ActionType, attack.Value);
            if (!Enum.IsDefined(profile.ActionType, action) || IsNativeLifecycleAction(action))
                return;
            var randomState = UnityEngine.Random.state;
            try
            {
                var multiplayer = Main.Multiplayer;
                actor.Target = attack.Target == multiplayer.PlayerName ? Core.Logic?.Penitent?.gameObject
                    : string.IsNullOrEmpty(attack.Target) ? null
                    : multiplayer.OtherPlayerManager.FindActivePlayer(attack.Target)?.gameObject;
                _replayingActor = component;
                BossNativeAttackAim.Set(actor, attack.Aim);
                UnityEngine.Random.InitState(attack.Seed);
                if (actor is Snake snake)
                    SierpesSync.BeginAttackReplay(snake, attack.Seed, attack.Option);
                profile.Launch.Invoke(component, profile.HasOption ? new[] { action, (object)attack.Option } : new[] { action });
            }
            catch (Exception exception)
            {
                ModLog.Warn($"[CoopBoss] Could not replay {actor.name}/{action}: {exception.GetBaseException().Message}");
            }
            finally
            {
                if (actor is Snake)
                    SierpesSync.EndAttackReplay();
                UnityEngine.Random.state = randomState;
                _replayingActor = null;
            }
            return;
        }
    }
}
