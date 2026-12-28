using Blasphemous.ModdingAPI;
using Framework.Managers;
using HarmonyLib;
using System;
using System.Collections;
using System.Globalization;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.Players
{
    [HarmonyPatch(typeof(Tools.Playmaker.Action.AudioOneShot), "OnEnter")]
    internal sealed class RemotePortalTravel : MonoBehaviour
    {
        internal const string EventPrefix = "coop/native-interaction/";
        private OtherPlayerScript player;
        private SpriteRenderer localBody;
        private const string ArrivalBlocker = "COOP_PORTAL_ARRIVAL";
        private static RemotePortalTravel localArrival;
        private const string ArrivalSound = "event:/SFX/Level/TeleportOut";
        private bool restoreLocalBody;
        private static string pendingDestination;
        private static PortalArrival activeArrival;
        private string interaction;
        private Vector3 anchor;
        private Animator playback;
        private int animationState;
        private float duration;
        private float elapsed;
        private bool finished;
        private string queuedExit;

        private sealed class PortalArrival
        {
            internal readonly object Level;
            internal bool SoundPlayed;
            internal bool VisualReady;

            internal PortalArrival(object level) => Level = level;
        }

        private static bool Prefix(Tools.Playmaker.Action.AudioOneShot __instance)
        {
            var multiplayer = Main.Multiplayer;
            var local = Core.Logic?.Penitent;
            if (multiplayer?.NetworkManager.IsConnected != true || !multiplayer.CurrentlyInLevel || local == null)
                return true;

            string sound = __instance.audioId.Value;
            string kind;
            switch (sound)
            {
                case "event:/SFX/Level/Teleporting":
                    kind = "portal-in";
                    break;
                case ArrivalSound:
                    kind = "portal-out";
                    break;
                case "event:/SFX/Level/PenitentKneel":
                    kind = "altar-in";
                    break;
                case "event:/SFX/Level/Checkpoint Finish":
                    kind = "altar-out";
                    break;
                default:
                    return true;
            }

            // These paths can be used by other objects. Relay the portal and altar FSM states.
            string state = __instance.State?.Name ?? string.Empty;
            bool portal = kind.StartsWith("portal", StringComparison.Ordinal);
            if (portal ? state != "FX in" && state != "FX out" :
                state.IndexOf("kneel", StringComparison.OrdinalIgnoreCase) < 0 &&
                state.IndexOf("raising", StringComparison.OrdinalIgnoreCase) < 0)
                return true;

            var level = Core.LevelManager?.currentLevel;
            if (kind == "portal-out" && level != null)
            {
                if (ReferenceEquals(activeArrival?.Level, level))
                {
                    if (localArrival != null)
                        localArrival.EndVisual();
                    if (activeArrival.SoundPlayed)
                    {
                        __instance.Finish();
                        return false;
                    }

                    activeArrival.SoundPlayed = true;
                    return true;
                }

                if (pendingDestination == level.LevelName)
                    activeArrival = new PortalArrival(level) { SoundPlayed = true };
            }

            Vector3 point = local.transform.position;
            InteractableSoundSync.Send(sound, 0f, point, false);
            Main.Instance.StartCoroutine(CaptureAnimation(kind, point, level));
            return true;
        }

        internal static void RememberDestination(string scene)
        {
            ResetArrival();
            pendingDestination = scene;
            Core.Input?.SetBlocker(ArrivalBlocker, true);
        }

        internal static void ResetArrival()
        {
            pendingDestination = null;
            activeArrival = null;
            if (localArrival != null)
                localArrival.EndVisual();
            Core.Input?.SetBlocker(ArrivalBlocker, false);
        }

        internal static void OnLevelEntered(string scene)
        {
            bool arrived = pendingDestination == scene;
            pendingDestination = null;
            if (!arrived)
            {
                ResetArrival();
                return;
            }

            var local = Core.Logic?.Penitent;
            var level = Core.LevelManager?.currentLevel;
            if (local == null || level == null)
            {
                ResetArrival();
                return;
            }
            if (ReferenceEquals(activeArrival?.Level, level))
            {
                Core.Input?.SetBlocker(ArrivalBlocker, false);
                return;
            }

            Core.Input?.SetBlocker(ArrivalBlocker, true);

            Vector3 point = local.transform.position;
            var arrival = activeArrival = new PortalArrival(level);
            InteractableSoundSync.Send(ArrivalSound, 0f, point, false);
            Animator source = FindPortalExit(point, out int hash);
            if (source != null && local.SpriteRenderer != null)
            {
                SendAnimation("portal-out", source, hash, source.transform.position, local.SpriteRenderer.flipX);
                localArrival = CreateVisual(source, hash, source.transform.position,
                    local.SpriteRenderer.flipX, local.transform, "portal-out");
                localArrival.localBody = local.SpriteRenderer;
                localArrival.restoreLocalBody = local.SpriteRenderer.enabled;
                local.SpriteRenderer.enabled = false;
                point = source.transform.position;
            }
            else
            {
                ModLog.Warn("[CoopInteraction] Native arrival animator or player sprite not found");
                Core.Input?.SetBlocker(ArrivalBlocker, false);
            }

            Main.Instance.StartCoroutine(PlayArrivalAfterFade(arrival, point));
        }

        private static IEnumerator PlayArrivalAfterFade(PortalArrival arrival, Vector3 point)
        {
            float deadline = Time.realtimeSinceStartup + 3f;
            do
            {
                yield return null;
                if (!ReferenceEquals(activeArrival, arrival) || arrival.SoundPlayed ||
                    !ReferenceEquals(Core.LevelManager?.currentLevel, arrival.Level))
                    yield break;
            }
            while (Core.UI?.Fade?.IsActive == true && Time.realtimeSinceStartup < deadline);

            arrival.SoundPlayed = Audio.PlayerAudioSyncManager.PlayEnemySpatialKey(ArrivalSound, point, eventPath: true);
            arrival.VisualReady = true;
        }

        private static Animator FindPortalExit(Vector3 point, out int hash)
        {
            int state = Animator.StringToHash("Base Layer.Teleport Out");
            Animator result = null;
            float nearest = 36f;
            foreach (var candidate in Resources.FindObjectsOfTypeAll<Animator>())
            {
                if (!candidate.gameObject.scene.IsValid() || candidate.runtimeAnimatorController == null ||
                    candidate.layerCount == 0 || !candidate.HasState(0, state))
                    continue;
                float distance = (candidate.transform.position - point).sqrMagnitude;
                if (distance <= nearest)
                {
                    nearest = distance;
                    result = candidate;
                }
            }
            hash = state;
            return result;
        }

        private static void SendAnimation(string kind, Animator animator, int hash, Vector3 point, bool flip)
        {
            string data = string.Format(CultureInfo.InvariantCulture, "{0}/{1:R}/{2:R}/{3:R}/{4}/{5}/{6}",
                kind, point.x, point.y, point.z, hash, flip ? "1" : "0", animator.runtimeAnimatorController.name);
            Main.Multiplayer.PlayerAudioSyncManager.Send(EventPrefix + data);
        }

        private static IEnumerator CaptureAnimation(string kind, Vector3 point, object level)
        {
            bool portal = kind.StartsWith("portal", StringComparison.Ordinal);
            bool entering = kind.EndsWith("-in", StringComparison.Ordinal);
            float deadline = Time.realtimeSinceStartup + 0.55f;
            if (portal)
                yield return new WaitForEndOfFrame();
            while (Time.realtimeSinceStartup < deadline)
            {
                if (!ReferenceEquals(level, Core.LevelManager?.currentLevel) ||
                    Main.Multiplayer?.NetworkManager.IsConnected != true)
                    yield break;

                foreach (var animator in FindObjectsOfType<Animator>())
                {
                    if (animator.runtimeAnimatorController == null || animator.layerCount == 0 ||
                        (animator.transform.position - point).sqrMagnitude > 16f ||
                        animator.GetComponentInParent<OtherPlayerScript>() != null)
                        continue;

                    bool next = animator.IsInTransition(0);
                    var state = next ? animator.GetNextAnimatorStateInfo(0) : animator.GetCurrentAnimatorStateInfo(0);
                    var clips = next ? animator.GetNextAnimatorClipInfo(0) : animator.GetCurrentAnimatorClipInfo(0);
                    foreach (var info in clips)
                    {
                        string name = info.clip.name;
                        if (!Matches(name, state, portal, entering))
                            continue;

                        var renderer = animator.GetComponentInChildren<SpriteRenderer>(true);
                        SendAnimation(kind, animator, state.fullPathHash, animator.transform.position,
                            renderer != null && renderer.flipX);
                        yield break;
                    }
                }
                yield return new WaitForEndOfFrame();
            }

            if (!entering)
                Main.Multiplayer.PlayerAudioSyncManager.Send(EventPrefix + "release");
            ModLog.Warn("[CoopInteraction] Native animation not found for " + kind);
        }

        private static bool Matches(string clip, AnimatorStateInfo state, bool portal, bool entering)
        {
            string name = clip.ToLowerInvariant().Replace(' ', '_');
            if (portal)
                return state.IsName(entering ? "Base Layer.Teleport In" : "Base Layer.Teleport Out") ||
                    (name.Contains("penitent_crossing_teleport") &&
                    (entering ? name.EndsWith("_in", StringComparison.Ordinal) : name.EndsWith("_out", StringComparison.Ordinal)));

            if (!entering && (state.IsName("Base Layer.Stand Up") || state.IsName("Base Layer.Raising")))
                return true;

            return name.Contains("knee") && (entering ? !name.Contains("end") && !name.Contains("stand") &&
                !name.Contains("rais") && !name.Contains("_up") :
                name.Contains("end") || name.Contains("stand") || name.Contains("rais") || name.Contains("_up"));
        }

        internal static void Play(OtherPlayerScript player, string message)
        {
            string[] fields = message.Substring(EventPrefix.Length).Split(new[] { '/' }, 7);
            var previous = player.GetComponentInChildren<RemotePortalTravel>();
            if (fields[0] == "release")
            {
                if (previous != null)
                    previous.EndVisual();
                return;
            }
            if (fields.Length != 7 || (fields[0] != "portal-in" && fields[0] != "portal-out" &&
                fields[0] != "altar-in" && fields[0] != "altar-out") ||
                !InteractableSoundSync.TryNumber(fields[1], out float x) ||
                !InteractableSoundSync.TryNumber(fields[2], out float y) ||
                !InteractableSoundSync.TryNumber(fields[3], out float z) ||
                !int.TryParse(fields[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out int hash) ||
                (fields[5] != "0" && fields[5] != "1"))
                return;

            if (previous != null && !previous.finished && fields[0].EndsWith("-out", StringComparison.Ordinal))
            {
                previous.queuedExit = message;
                return;
            }

            var point = new Vector3(x, y, z);
            Animator source = null;
            float nearest = 16f;
            foreach (var candidate in Resources.FindObjectsOfTypeAll<Animator>())
            {
                if (!candidate.gameObject.scene.IsValid() || candidate.runtimeAnimatorController?.name != fields[6] ||
                    candidate.GetComponentInParent<OtherPlayerScript>() != null || !candidate.HasState(0, hash))
                    continue;
                float distance = (candidate.transform.position - point).sqrMagnitude;
                if (distance <= nearest)
                {
                    nearest = distance;
                    source = candidate;
                }
            }
            if (source == null)
            {
                if (previous != null && fields[0].EndsWith("-out", StringComparison.Ordinal))
                    previous.EndVisual();
                return;
            }

            var effect = CreateVisual(source, hash, point, fields[5] == "1", player.transform, fields[0]);
            player.SuppressBodyForInteractionVisual();
            if (previous != null)
                previous.EndVisual();
            effect.player = player;
            if (effect.interaction.StartsWith("portal-", StringComparison.Ordinal))
                player.PortalHudHidden = true;
        }

        private static RemotePortalTravel CreateVisual(Animator source, int hash, Vector3 point, bool flipped,
            Transform parent, string interaction)
        {
            var visual = new GameObject("Native interaction playback");
            visual.SetActive(false);
            visual.transform.SetParent(parent, false);
            visual.transform.position = point;
            visual.transform.rotation = source.transform.rotation;
            visual.transform.localScale = source.transform.lossyScale;
            RemoteCherubRespawn.CopySprites(source.transform, visual.transform, flipped);
            var animator = visual.AddComponent<Animator>();
            animator.runtimeAnimatorController = source.runtimeAnimatorController;
            animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            animator.fireEvents = false;
            var effect = visual.AddComponent<RemotePortalTravel>();
            effect.interaction = interaction;
            effect.anchor = point;
            effect.playback = animator;
            effect.animationState = hash;
            visual.SetActive(true);
            animator.Play(hash, 0, 0f);
            animator.Update(0f);
            var state = animator.GetCurrentAnimatorStateInfo(0);
            effect.duration = Mathf.Max(0.05f, state.length / Mathf.Max(0.01f, Mathf.Abs(state.speed * state.speedMultiplier)));
            animator.speed = 0f;
            return effect;
        }

        private void LateUpdate()
        {
            transform.position = anchor;
            if (finished)
                return;

            if (ReferenceEquals(localArrival, this) && activeArrival?.VisualReady != true)
                return;

            elapsed += Time.deltaTime;
            playback.Play(animationState, 0, Mathf.Min(0.999f, elapsed / duration));
            playback.Update(0f);
            if (elapsed < duration)
                return;

            finished = true;
            if (!string.IsNullOrEmpty(queuedExit))
            {
                Play(player, queuedExit);
                return;
            }

            if (interaction.EndsWith("-out", StringComparison.Ordinal))
                EndVisual();
            else if (interaction == "portal-in")
                foreach (var renderer in GetComponentsInChildren<SpriteRenderer>(true))
                    renderer.enabled = false;
        }

        private void EndVisual()
        {
            ReleaseBody();
            gameObject.SetActive(false);
            Destroy(gameObject);
        }

        private void OnDestroy() => ReleaseBody();

        private void ReleaseBody()
        {
            if (player != null)
            {
                player.ReleaseBodyFromInteractionVisual();
                if (interaction.StartsWith("portal-", StringComparison.Ordinal))
                    player.PortalHudHidden = false;
            }
            player = null;

            if (localBody != null)
                localBody.enabled = restoreLocalBody;
            localBody = null;
            if (ReferenceEquals(localArrival, this))
            {
                localArrival = null;
                Core.Input?.SetBlocker(ArrivalBlocker, false);
            }
        }
    }

    [HarmonyPatch(typeof(SpawnManager), nameof(SpawnManager.Teleport), typeof(Framework.FrameworkCore.TeleportDestination))]
    internal static class RemotePortalDestinationPatch
    {
        private static void Prefix(Framework.FrameworkCore.TeleportDestination __0)
        {
            var multiplayer = Main.Multiplayer;
            var local = Core.Logic?.Penitent;
            if (multiplayer?.NetworkManager.IsConnected != true || local == null || __0 == null)
                return;

            foreach (var portal in UnityEngine.Object.FindObjectsOfType<Tools.Level.Teleport>())
                if ((portal.transform.position - local.transform.position).sqrMagnitude <= 36f)
                {
                    RemotePortalTravel.RememberDestination(__0.sceneName);
                    return;
                }
        }
    }
}

