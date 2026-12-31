using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Client.Audio;
using Blasphemous.Multiplayer.Client.Players;
using Blasphemous.Multiplayer.Client.ProgressSync;
using Blasphemous.Multiplayer.Common.Enums;
using Framework.Managers;
using Gameplay.GameControllers.Entities;
using HarmonyLib;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using Tools.Level.Actionables;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client
{
    internal sealed class BreakableSyncManager
    {
        internal const string GlassRoom = "D17Z01S03";
        private static readonly FieldInfo DestroyedField = AccessTools.Field(typeof(BreakableObject), "destroyed");
        private static readonly MethodInfo GetHashId = AccessTools.PropertyGetter(typeof(BreakableObject), "GetHashId");
        private static readonly FieldInfo AnimatorField = AccessTools.Field(typeof(BreakableObject), "animator");
        private static readonly FieldInfo SpriteField = AccessTools.Field(typeof(BreakableObject), "spriteRenderer");
        private static readonly FieldInfo DamageAreaField = AccessTools.Field(typeof(BreakableObject), "damageArea");
        private static readonly FieldInfo TriggerField = AccessTools.Field(typeof(BreakableObject), "breakTrigger");
        private static readonly MethodInfo SoftDisable = AccessTools.Method(typeof(BreakableObject), "SoftDisable");
        private static readonly MethodInfo HardDisable = AccessTools.Method(typeof(BreakableObject), "HardDisable");
        private static readonly MethodInfo RunBreakInteraction = AccessTools.Method(typeof(BreakableInteractor), "OnBroken");
        private readonly HashSet<BreakableInteractor> _remoteInteractions = new();
        private readonly Dictionary<string, BreakableObject> _objects = new();
        private readonly Dictionary<BreakableObject, string> _keys = new();
        private readonly HashSet<string> _ambiguous = new();
        private readonly HashSet<string> _broken = new();
        private readonly Dictionary<string, Hit> _pending = new();
        private string _scene = string.Empty;
        private int _epoch;
        private bool _ready;
        private BreakableObject _approved;
        private float _pendingTears;

        internal void Reset()
        {
            LeaveScene();
            _pendingTears = 0f;
        }

        internal void ReceiveTears(float amount)
        {
            if (amount > 0f && !float.IsInfinity(amount + _pendingTears))
                _pendingTears += amount;
        }

        internal void UpdateRewards()
        {
            var player = Core.Logic?.Penitent;
            var tears = player?.Stats?.Purge;
            if (_pendingTears <= 0f || tears == null || player.Dead || !Main.Multiplayer.CurrentlyInLevel)
                return;

            tears.Current += _pendingTears;
            _pendingTears = 0f;
        }

        internal void EnterScene(string scene)
        {
            LeaveScene();
            _scene = scene;
            foreach (var item in Resources.FindObjectsOfTypeAll<BreakableObject>())
                Register(item);
        }

        internal void LeaveScene()
        {
            _scene = string.Empty;
            _ready = false;
            _objects.Clear();
            _keys.Clear();
            _ambiguous.Clear();
            _remoteInteractions.RemoveWhere(interaction => interaction == null);
            _broken.Clear();
            _pending.Clear();
        }

        internal void Register(BreakableObject item)
        {
            if (string.IsNullOrEmpty(_scene) || item == null || item.GetType() != typeof(BreakableObject) ||
                _keys.ContainsKey(item))
                return;

            // Logical level IDs omit the suffix of the Unity scene layers.
            var layer = item.gameObject.scene;
            if (!layer.isLoaded || !IsRoomLayer(_scene, layer.name))
                return;

            string key = GetKey(item);
            if (Encoding.UTF8.GetByteCount(key) > 1024 || _ambiguous.Contains(key))
                return;
            if (_objects.TryGetValue(key, out var other) && other != item)
            {
                _keys.Remove(other);
                _objects.Remove(key);
                _ambiguous.Add(key);
                ModLog.Warn("[CoopWorld] Ambiguous breakable in " + _scene + ": " + key);
                return;
            }

            _objects[key] = item;
            _keys[item] = key;
            if (_ready)
                ApplyState(key, item);
        }

        internal static bool IsRoomLayer(string room, string layer) =>
            layer == room || (!string.IsNullOrEmpty(layer) &&
                layer.StartsWith(room + "_", System.StringComparison.Ordinal));

        private static string GetKey(BreakableObject item)
        {
            string id = item.GetPersistenID();
            if (!string.IsNullOrEmpty(id))
                return "id:" + id;

            var path = new StringBuilder();
            for (Transform part = item.transform; part != null; part = part.parent)
                path.Insert(0, part.name.Length.ToString(CultureInfo.InvariantCulture) + ":" + part.name);
            Vector3 p = item.transform.position;
            return "path:" + item.gameObject.scene.name + ":" + path + "@" +
                string.Format(CultureInfo.InvariantCulture, "{0:R},{1:R},{2:R}", p.x, p.y, p.z);
        }

        internal bool AllowNativeBreak(BreakableObject item, Hit hit)
        {
            if (_approved == item || !Main.Multiplayer.NetworkManager.IsConnected ||
                DestroyedField == null || SoftDisable == null || HardDisable == null)
                return true;

            if (!_keys.TryGetValue(item, out string key))
            {
                Register(item);
                if (!_keys.TryGetValue(item, out key))
                    return true;
            }

            if (_broken.Contains(key) || _pending.ContainsKey(key) || IsBroken(item) ||
                !(AnimatorField?.GetValue(item) is Animator animator) || animator == null)
                return false;

            _pending.Add(key, hit);
            if (_ready)
                Main.Multiplayer.NetworkManager.SendBreakable(BreakableMessage.Request, _epoch, key);
            return false;
        }

        internal void Receive(BreakableMessage message, int epoch, string scene, string key, bool? flipX = null)
        {
            if (message == BreakableMessage.Reset)
            {
                _epoch = epoch;
                GuestWorldBaseline.ClearSessionBrokenObjects();
                // The game clears the full hash list only on the PC using the altar.
                // Restore registered objects first so Restore can remove their local flags.
                _broken.Clear();
                _pending.Clear();
                foreach (var pair in _objects)
                    ApplyState(pair.Key, pair.Value);
                Core.Logic?.BreakableManager?.Reset();
                return;
            }
            if (string.IsNullOrEmpty(_scene) || scene != _scene)
                return;

            if (message == BreakableMessage.RoomReady)
            {
                _epoch = epoch;
                _ready = true;
                ModLog.Info($"[CoopWorld] Room {_scene}: registered {_objects.Count} breakables, received {_broken.Count} broken");
                foreach (var pair in _objects)
                    ApplyState(pair.Key, pair.Value);
                foreach (string pending in new List<string>(_pending.Keys))
                {
                    if (_broken.Contains(pending))
                        _pending.Remove(pending);
                    else
                        Main.Multiplayer.NetworkManager.SendBreakable(BreakableMessage.Request, _epoch, pending);
                }
                return;
            }

            if (message == BreakableMessage.Broken && (!_ready || epoch == _epoch))
            {
                _broken.Add(key);
                _pending.Remove(key);
                if (_ready && _objects.TryGetValue(key, out var item))
                    ApplyState(key, item, animate: true, flipX: flipX);
                return;
            }

            if (!_ready || epoch != _epoch)
                return;
            if (message == BreakableMessage.Busy)
                _pending.Remove(key);
            else if (message == BreakableMessage.Granted)
                ApplyGrant(key);
        }

        private void ApplyGrant(string key)
        {
            var tears = Core.Logic?.Penitent?.Stats?.Purge;
            float before = tears?.Current ?? 0f;
            try
            {
                if (_pending.TryGetValue(key, out Hit hit) && _objects.TryGetValue(key, out var item) &&
                    item != null && !IsBroken(item))
                {
                    _approved = item;
                    item.Damage(hit);
                }
            }
            catch (System.Exception exception)
            {
                ModLog.Warn($"[CoopWorld] Native break failed in {_scene}: {exception.Message}");
            }
            finally
            {
                bool applied = _approved != null && IsBroken(_approved);
                if (applied)
                    _broken.Add(key);
                _pending.Remove(key);
                bool? flipX = applied && SpriteField?.GetValue(_approved) is SpriteRenderer sprite && sprite != null
                    ? sprite.flipX : (bool?)null;
                _approved = null;
                float reward = applied ? Mathf.Max(0f, (tears?.Current ?? before) - before) : 0f;
                Main.Multiplayer.NetworkManager.SendBreakable(
                    applied ? BreakableMessage.Commit : BreakableMessage.Cancel, _epoch, key, reward, flipX);
            }
        }

        private static bool IsBroken(BreakableObject item) =>
            DestroyedField?.GetValue(item) is true ||
            (GetHashId?.Invoke(item, null) is int hash && Core.Logic?.BreakableManager?.ContainsBreakable(hash) == true);

        private void ApplyState(string key, BreakableObject item, bool animate = false, bool? flipX = null)
        {
            if (item == null || DestroyedField == null)
                return;
            bool shouldBreak = _broken.Contains(key) ||
                (GetHashId?.Invoke(item, null) is int hash && GuestWorldBaseline.StartedBrokenInSession(hash));
            ApplyNativeState(item, shouldBreak, animate, flipX);
        }

        private void ApplyNativeState(BreakableObject item, bool shouldBreak, bool animate, bool? flipX)
        {
            if ((DestroyedField.GetValue(item) is true) == shouldBreak && IsBroken(item) == shouldBreak)
                return;
            if (DamageAreaField?.GetValue(item) is not DamageArea damageArea || damageArea == null ||
                damageArea.DamageAreaCollider == null || AnimatorField?.GetValue(item) is not Animator animator || animator == null)
                return;
            if (!shouldBreak)
            {
                // Restore checks the local field even when the saved hash disabled the glass.
                DestroyedField.SetValue(item, true);
                item.Restore();
                return;
            }

            var interaction = animate ? item.GetComponent<BreakableInteractor>() : null;
            if (!animate || !TryAnimateBreak(item, flipX))
            {
                var disable = item.SoftDisableWhenBroken ? SoftDisable : HardDisable;
                if (disable == null)
                    return;
                disable.Invoke(item, null);
            }
            DestroyedField.SetValue(item, true);
            if (GetHashId?.Invoke(item, null) is int hash)
                Core.Logic?.BreakableManager?.AddBreakable(hash);

            if (interaction != null && RunBreakInteraction != null && _remoteInteractions.Add(interaction))
            {
                try
                {
                    // Preserve the game's configured delay and linked targets.
                    RunBreakInteraction.Invoke(interaction, null);
                }
                catch (System.Exception exception)
                {
                    _remoteInteractions.Remove(interaction);
                    ModLog.Warn($"[CoopWorld] Could not replay break interaction in {_scene}: {exception.Message}");
                }
            }
        }

        internal void RestoreRoomState(BreakableObject item)
        {
            if (_ready && item != null && _keys.TryGetValue(item, out string key))
                ApplyState(key, item);
        }

        internal bool ConsumeRemoteInteraction(BreakableInteractor interaction) => _remoteInteractions.Remove(interaction);

        private static bool TryAnimateBreak(BreakableObject item, bool? flipX)
        {
            var animator = AnimatorField?.GetValue(item) as Animator;
            var damageArea = DamageAreaField?.GetValue(item) as DamageArea;
            var collider = damageArea != null ? damageArea.DamageAreaCollider : null;
            var trigger = TriggerField?.GetValue(item) as string;
            if (animator == null || !animator.isActiveAndEnabled || collider == null ||
                string.IsNullOrEmpty(trigger))
                return false;

            if (flipX.HasValue && SpriteField?.GetValue(item) is SpriteRenderer sprite && sprite != null)
                sprite.flipX = flipX.Value;
            animator.SetTrigger(trigger);
            collider.enabled = false;
            return true;
        }

    }

    [HarmonyPatch]
    internal static class PersistentBreakableDiagnostics
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(PersistentBreakableObject), "DestroyWall");
            yield return AccessTools.Method(typeof(BreakableWall), "DestroyWall");
        }

        private static void Prefix(Component __instance)
        {
            string room = Core.LevelManager?.currentLevel?.LevelName;
            if (Main.Multiplayer?.NetworkManager?.IsConnected != true || __instance == null ||
                string.IsNullOrEmpty(room) || !BreakableSyncManager.IsRoomLayer(room, __instance.gameObject.scene.name))
                return;
            string id = __instance is PersistentBreakableObject persistent
                ? persistent.GetPersistenID() : ((__instance as BreakableWall)?.GetPersistenID());
            ModLog.Info($"[CoopWorld] Native break room={room} type={__instance.GetType().Name} object={__instance.name} id={id}");
        }
    }

    [HarmonyPatch(typeof(BreakableInteractor), "ActivateActionable")]
    internal static class BreakableRemoteInteractionPatch
    {
        private static bool Prefix(BreakableInteractor __instance, out bool? __state)
        {
            __state = null;
            var multiplayer = Main.Multiplayer;
            if (multiplayer?.BreakableSyncManager?.ConsumeRemoteInteraction(__instance) != true)
                return true;

            if (__instance == null || !multiplayer.NetworkManager.IsConnected ||
                !BreakableSyncManager.IsRoomLayer(Core.LevelManager?.currentLevel?.LevelName, __instance.gameObject.scene.name))
                return false;

            __state = multiplayer.ProgressManager.BeginRemoteAction();
            return true;
        }

        private static System.Exception Finalizer(bool? __state, System.Exception __exception)
        {
            if (__state.HasValue)
                Main.Multiplayer.ProgressManager.EndRemoteAction(__state.Value);
            return __exception;
        }
    }

    [HarmonyPatch(typeof(BreakableObject), "Start")]
    internal static class BreakableRegisterPatch
    {
        private static void Postfix(BreakableObject __instance) =>
            Main.Multiplayer?.BreakableSyncManager?.Register(__instance);
    }

    [HarmonyPatch(typeof(BreakableObject), nameof(BreakableObject.SetCurrentPersistentState))]
    internal static class BreakableLoadSyncPatch
    {
        private static void Postfix(BreakableObject __instance) =>
            Main.Multiplayer?.BreakableSyncManager?.RestoreRoomState(__instance);
    }

    [HarmonyPatch(typeof(BreakableObject), nameof(BreakableObject.Damage))]
    internal static class BreakableDamageSyncPatch
    {
        private static bool Prefix(BreakableObject __instance, Hit hit, bool ___destroyed, string ___destroySound)
        {
            bool allowed = Main.Multiplayer?.BreakableSyncManager?.AllowNativeBreak(__instance, hit) ?? true;
            if (allowed && !___destroyed && PenitentNativeOneShot.TracingGlass &&
                hit.AttackingEntity == Core.Logic?.Penitent?.gameObject)
                ModLog.Info($"[CoopDiag][Glass] Damage on {__instance.name}, hit sound={hit.HitSoundId}, break sound={___destroySound}");
            return allowed;
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var playSfx = AccessTools.DeclaredMethod(typeof(FMODAudioManager), nameof(FMODAudioManager.PlaySfx),
                new[] { typeof(string), typeof(float) });
            var playBreakSound = AccessTools.DeclaredMethod(typeof(BreakableDamageSyncPatch), nameof(PlayBreakSound));
            foreach (var instruction in instructions)
            {
                if (instruction.Calls(playSfx))
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(instruction);
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = playBreakSound;
                }
                yield return instruction;
            }
        }

        private static void PlayBreakSound(FMODAudioManager audio, string sound, float delay, BreakableObject item)
        {
            string room = Core.LevelManager?.currentLevel?.LevelName;
            if (!EnemySync.CanShareAudio || !BreakableSyncManager.IsRoomLayer(room, item.gameObject.scene.name))
            {
                audio.PlaySfx(sound, delay);
                return;
            }

            var previous = WorldNativeAudioSync.EnterEmitter(item.transform);
            try { audio.PlaySfx(sound, delay); }
            finally { WorldNativeAudioSync.Restore(previous); }
        }
    }
}
