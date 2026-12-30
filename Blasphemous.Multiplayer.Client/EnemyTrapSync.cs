using System.Collections.Generic;
using System.Globalization;
using Blasphemous.Multiplayer.Client.Players;
using Framework.Managers;
using Framework.Util;
using Gameplay.GameControllers.Enemies.CowardTrapper;
using Gameplay.GameControllers.Enemies.CowardTrapper.Attack;
using Gameplay.GameControllers.Entities;
using Gameplay.GameControllers.Penitent;
using HarmonyLib;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client;

internal static class EnemyTrapSync
{
    private sealed class Trap
    {
        internal CowardTrap Native;
        internal CowardTrapper Owner;
        internal string EnemyKey;
        internal bool Replica;
        internal Animator Animator;
        internal readonly List<SpriteRenderer> VisibleRenderers = new();
        internal float NextRequest;
    }

    private static readonly Dictionary<string, Trap> Traps = new();
    private static readonly Dictionary<CowardTrap, string> Ids = new();
    private static readonly System.Reflection.MethodInfo NativeHit =
        AccessTools.PropertyGetter(typeof(CowardTrap), "GetHit");
    private static readonly System.Reflection.MethodInfo NativeDispose =
        AccessTools.DeclaredMethod(typeof(CowardTrap), "Dispose");
    private static bool _creatingReplica;
    private static int _sequence;

    [HarmonyPatch(typeof(CowardTrap), nameof(CowardTrap.SetOwner))]
    private static class RegisterTrap
    {
        private static void Postfix(CowardTrap __instance, Entity __0)
        {
            if (_creatingReplica || __0 is not CowardTrapper owner ||
                !EnemySync.IsAuthoritativeEnemy(owner) || !EnemySync.TryGetEnemyKey(owner, out string key))
                return;
            if (Ids.TryGetValue(__instance, out string previous))
                End(previous);
            string id = EnemySync.RoomVersion.ToString(CultureInfo.InvariantCulture) + "-" +
                (++_sequence).ToString(CultureInfo.InvariantCulture);
            Remember(id, __instance, owner, key, replica: false);
        }
    }

    private static Trap Remember(string id, CowardTrap effect, CowardTrapper owner, string key, bool replica)
    {
        var trap = new Trap { Native = effect, Owner = owner, EnemyKey = key, Replica = replica };
        Traps.Add(id, trap);
        Ids.Add(effect, id);
        if (replica)
        {
            // The existing sprite stream draws the authoritative animation.
            // Keep the native trap only as a local target for the Penitent.
            var animator = effect.GetComponent<Animator>();
            if (animator != null && animator.enabled)
            {
                trap.Animator = animator;
                animator.enabled = false;
            }
            foreach (var renderer in effect.GetComponentsInChildren<SpriteRenderer>(true))
                if (renderer.enabled)
                {
                    trap.VisibleRenderers.Add(renderer);
                    renderer.enabled = false;
                }
        }
        return trap;
    }

    internal static void SendFrames()
    {
        foreach (var entry in new List<KeyValuePair<string, Trap>>(Traps))
        {
            var trap = entry.Value;
            if (trap.Replica)
                continue;
            if (trap.Native == null || !trap.Native.gameObject.activeInHierarchy)
            {
                End(entry.Key);
                continue;
            }
            var transform = trap.Native.transform;
            var position = transform.position;
            Send("trap-state/" + entry.Key + "/" + trap.EnemyKey + "/" +
                string.Format(CultureInfo.InvariantCulture, "{0:R}/{1:R}/{2:R}/{3:R}/{4}",
                    position.x, position.y, position.z, transform.eulerAngles.z, IsArmed(trap) ? 1 : 0));
        }
    }

    internal static bool Receive(string[] parts, bool executor)
    {
        if (parts[1] == "trap-end" && parts.Length == 3)
        {
            Remove(parts[2]);
            return true;
        }
        if (parts[1] != "trap-state")
            return false;
        if (parts.Length != 9 || (parts[8] != "0" && parts[8] != "1") ||
            !InteractableSoundSync.TryNumber(parts[4], out float x) ||
            !InteractableSoundSync.TryNumber(parts[5], out float y) ||
            !InteractableSoundSync.TryNumber(parts[6], out float z) ||
            !InteractableSoundSync.TryNumber(parts[7], out float angle))
            return true;

        string id = parts[2];
        bool armed = parts[8] == "1";
        var position = new Vector3(x, y, z);
        if (Traps.TryGetValue(id, out var trap) && trap.Replica &&
            (trap.Native == null || !trap.Native.gameObject.activeInHierarchy))
        {
            Remove(id);
            trap = null;
        }
        if (trap == null)
        {
            if (!armed || EnemySync.FindRoomEnemy(parts[3]) is not CowardTrapper owner || owner == null)
                return true;
            var effect = Spawn(owner, position, angle);
            if (effect == null)
                return true;
            trap = Remember(id, effect, owner, parts[3], replica: !executor);
            if (executor)
            {
                owner.Behaviour.AddTrap(effect);
                UniversalProjectileSync.ObserveNativeEffect(owner, effect.gameObject, null);
            }
        }
        if (trap.Replica && trap.Native != null)
        {
            trap.Native.transform.position = position;
            trap.Native.transform.rotation = Quaternion.Euler(0f, 0f, angle);
            if (trap.Native.AttackArea?.WeaponCollider is Collider2D collider)
                collider.enabled = armed;
        }
        return true;
    }

    private static CowardTrap Spawn(CowardTrapper owner, Vector3 position, float angle)
    {
        if (owner.Attack == null)
            return null;
        try
        {
            _creatingReplica = true;
            var effect = owner.Attack.SummonAreaOnPoint(position, angle, 1f, null)?.GetComponent<CowardTrap>();
            if (effect != null)
                effect.SetOwner(owner);
            return effect;
        }
        finally
        {
            _creatingReplica = false;
        }
    }

    [HarmonyPatch(typeof(FMODAudioManager), nameof(FMODAudioManager.PlaySfx), new[] { typeof(string), typeof(float) })]
    private static class ReplicaGrowSound
    {
        private static bool Prefix() => !_creatingReplica;
    }

    [HarmonyPatch(typeof(CowardTrap), "OnUpdate")]
    private static class ReplicaLifetime
    {
        private static bool Prefix(CowardTrap __instance) => !TryGetReplica(__instance, out _, out _);
    }

    [HarmonyPatch(typeof(CowardTrap), "OnEnter")]
    private static class TrapContact
    {
        private static bool Prefix(CowardTrap __instance, Collider2DParam __1)
        {
            if (!TryGetReplica(__instance, out string id, out var trap))
                return true;
            var hitPlayer = __1?.Collider2DArg?.GetComponentInParent<Penitent>();
            if (hitPlayer != null && hitPlayer == Core.Logic?.Penitent && !hitPlayer.Dead)
                RequestUse(id, trap, contact: true);
            return false;
        }
    }

    [HarmonyPatch(typeof(CowardTrap), nameof(CowardTrap.Damage))]
    private static class TrapAttack
    {
        private static bool Prefix(CowardTrap __instance, Hit __0)
        {
            if (!TryGetReplica(__instance, out string id, out var trap))
                return true;
            var source = __0.AttackingEntity;
            var player = Core.Logic?.Penitent;
            if (player != null && !player.Dead && source != null &&
                (source.GetComponentInParent<Penitent>() == player || PenitentSkillVisualSync.IsLocalAttackEffect(source)))
                RequestUse(id, trap, contact: false);
            return false;
        }
    }

    internal static void ApplyRequest(string sender, string id, bool contact)
    {
        if (!Traps.TryGetValue(id, out var trap) || trap.Replica || !IsArmed(trap))
            return;
        var player = Main.Multiplayer.OtherPlayerManager.FindActivePlayer(sender);
        if (player == null || player.IsDead)
            return;
        if (!contact)
        {
            trap.Native.Damage(default);
            return;
        }
        if (NativeHit?.Invoke(trap.Native, null) is not Hit hit || NativeDispose == null)
            return;

        EnemySync.RelayPlayerHit(sender, trap.Owner, hit);
        NativeDispose.Invoke(trap.Native, null);
    }

    private static bool IsArmed(Trap trap) =>
        trap.Native != null && trap.Native.gameObject.activeInHierarchy &&
        trap.Native.AttackArea?.WeaponCollider?.enabled == true;

    private static bool TryGetReplica(CowardTrap effect, out string id, out Trap trap)
    {
        trap = null;
        return Ids.TryGetValue(effect, out id) && Traps.TryGetValue(id, out trap) && trap.Replica;
    }

    private static void RequestUse(string id, Trap trap, bool contact)
    {
        if (!IsArmed(trap) || Time.unscaledTime < trap.NextRequest)
            return;
        trap.NextRequest = Time.unscaledTime + 0.15f;
        Send("trap-use/" + id + (contact ? "/1" : "/0"));
    }

    private static void Send(string message) => EnemySync.SendRoomEvent(message);

    private static void End(string id)
    {
        Send("trap-end/" + id);
        Remove(id);
    }

    private static void Remove(string id)
    {
        if (!Traps.TryGetValue(id, out var trap))
            return;
        Traps.Remove(id);
        Ids.Remove(trap.Native);
        if (!trap.Replica || trap.Native == null)
            return;
        trap.Native.gameObject.SetActive(false);
        if (trap.Animator != null)
            trap.Animator.enabled = true;
        foreach (var renderer in trap.VisibleRenderers)
            if (renderer != null)
                renderer.enabled = true;
    }

    internal static void Clear(bool reset = false)
    {
        foreach (string id in new List<string>(Traps.Keys))
        {
            var trap = Traps[id];
            if (reset && !trap.Replica && trap.Native != null)
                trap.Native.gameObject.SetActive(false);
            Remove(id);
        }
    }
}
