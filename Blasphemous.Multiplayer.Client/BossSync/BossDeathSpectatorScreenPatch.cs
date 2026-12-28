using Blasphemous.ModdingAPI;
using Framework.Managers;
using Gameplay.UI.Others.Buttons;
using Gameplay.UI;
using HarmonyLib;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace Blasphemous.Multiplayer.Client.BossSync
{
    // Use a transparent death overlay. Only boss fights can defer the continue prompt.
    [HarmonyPatch(typeof(DeadScreenWidget), "OnDead")]
    internal static class BossDeathSpectatorScreenPatch
    {
        private static readonly HashSet<int> ActiveSpectatorScreens = new();

        private static bool Prefix(DeadScreenWidget __instance)
        {
            Main.Multiplayer?.WorldResetManager?.OnLocalPlayerDied();
            BossSyncManager manager = Main.Multiplayer?.BossSyncManager;
            if (__instance == null || manager == null)
                return true;

            bool connected = Main.Multiplayer.NetworkManager.IsConnected;
            bool bossFight = connected && manager.HasLivingBossFight;
            if (!bossFight)
            {
                var spawn = Core.SpawnManager;
                if ((spawn.AutomaticRespawn && !spawn.IgnoreNextAutomaticRespawn) ||
                    Core.GameModeManager.IsCurrentMode(GameModeManager.GAME_MODES.BOSS_RUSH) ||
                    Core.Events.AreInMiriamLevel() ||
                    Core.GameModeManager.IsCurrentMode(GameModeManager.GAME_MODES.DEMAKE))
                {
                    ModLog.Info("[CoopDeath] Using the original special or automatic respawn");
                    return true;
                }

                spawn.IgnoreNextAutomaticRespawn = false;
            }
            if (connected)
                Main.Multiplayer.SpectatorCameraManager.BeginSpectating(bossFight);

            int id = __instance.GetInstanceID();
            if (ActiveSpectatorScreens.Add(id))
                __instance.StartCoroutine(ShowSpectatorScreen(__instance, bossFight ? manager : null, id));

            return false;
        }

        private static IEnumerator ShowSpectatorScreen(DeadScreenWidget widget, BossSyncManager manager, int id)
        {
            CanvasGroup title = widget.NormalGroup;
            CanvasGroup continuePrompt = widget.ContinueGroup;
            RectTransform promptTransform = continuePrompt != null
                ? continuePrompt.GetComponent<RectTransform>()
                : null;
            Vector2 originalPromptPosition = promptTransform != null
                ? promptTransform.anchoredPosition
                : Vector2.zero;
            List<Graphic> hiddenBackdrops = HideBlackBackdrops(title);

            Core.Input.SetBlocker("DEAD_SCREEN", true);
            Core.Audio.PlayOneShot(widget.eventSound, Vector3.zero);
            InvokeWidgetMethod(widget, "StartReverb");

            if (title != null)
            {
                title.alpha = 0;
                title.interactable = false;
                title.blocksRaycasts = false;
            }

            if (continuePrompt != null)
            {
                continuePrompt.alpha = 0;
                continuePrompt.interactable = false;
                continuePrompt.blocksRaycasts = false;
            }

            ModLog.Info($"[CoopDeath] Started {(manager != null ? "boss" : "exploration")} death screen. Hidden backdrops: {hiddenBackdrops.Count}");

            yield return WaitForDeathScreen(widget.DelayToAnimImage, manager);
            yield return FadeGroup(title, 1, widget.FadeImageTime, manager);
            yield return WaitForDeathScreen(Mathf.Max(0, widget.DelayToAnimText) + 2.5f, manager);
            yield return FadeGroup(title, 0, 1.25f, manager);

            while (widget != null && manager?.ShouldBlockBossRespawn() == true)
                yield return null;

            if (manager?.ShouldAutomaticallyRespawnAfterBossWipe() != true)
            {
                if (continuePrompt != null)
                {
                    if (promptTransform != null)
                        promptTransform.anchoredPosition = originalPromptPosition + new Vector2(0, 55);
                    continuePrompt.interactable = true;
                    continuePrompt.blocksRaycasts = true;
                    if (manager == null)
                        continuePrompt.alpha = 1f;
                    else
                        yield return FadeGroup(continuePrompt, 1, widget.FadeImageTime, manager);
                }

                // A held button from before the death still needs a fresh press.
                while (widget != null && Input.anyKey && manager?.ShouldAutomaticallyRespawnAfterBossWipe() != true)
                    yield return null;
                while (widget != null && !HasContinueInput() && manager?.ShouldAutomaticallyRespawnAfterBossWipe() != true)
                    yield return null;
            }

            if (widget != null)
            {
                Main.Multiplayer.SpectatorCameraManager.PrepareToRespawn();
                if (title != null)
                    title.alpha = 0;
                if (UIController.instance != null)
                    UIController.instance.HideBossHealth();
                foreach (Graphic graphic in hiddenBackdrops)
                {
                    if (graphic != null)
                        graphic.enabled = true;
                }

                string reason = manager?.ShouldAutomaticallyRespawnAfterBossWipe() == true
                    ? "Automatic boss party respawn" : "Continue confirmed";
                ModLog.Info($"[CoopDeath] {reason} in {Core.LevelManager.currentLevel?.LevelName}");
                Core.UI.Fade.Fade(true, 1.5f, 0, null);
                yield return new WaitForSecondsRealtime(1.5f);
                while (widget != null && (Core.LevelManager?.InsideChangeLevel == true ||
                       Main.Multiplayer.SpectatorCameraManager.ReturnBeforeRespawn()))
                    yield return null;
                if (widget != null)
                    CompleteRespawn(widget, id, promptTransform, originalPromptPosition);
                else
                    ActiveSpectatorScreens.Remove(id);
            }
            else
            {
                ActiveSpectatorScreens.Remove(id);
            }
        }

        private static IEnumerator WaitForDeathScreen(float duration, BossSyncManager manager)
        {
            if (manager == null)
            {
                yield return new WaitForSecondsRealtime(Mathf.Max(0, duration));
                yield break;
            }

            float until = Time.unscaledTime + duration;
            while (Time.unscaledTime < until && !manager.ShouldAutomaticallyRespawnAfterBossWipe())
                yield return null;
        }

        private static IEnumerator FadeGroup(CanvasGroup group, float target, float duration, BossSyncManager manager)
        {
            if (group == null || manager?.ShouldAutomaticallyRespawnAfterBossWipe() == true)
                yield break;

            float start = group.alpha;
            if (duration <= 0)
            {
                group.alpha = target;
                yield break;
            }

            float elapsed = 0;
            while (elapsed < duration)
            {
                if (group == null || manager?.ShouldAutomaticallyRespawnAfterBossWipe() == true)
                    yield break;
                elapsed += Time.unscaledDeltaTime;
                group.alpha = Mathf.Lerp(start, target, Mathf.Clamp01(elapsed / duration));
                yield return null;
            }
            group.alpha = target;
        }

        private static bool HasContinueInput()
        {
            // Tab is reserved for switching the spectator camera and should
            // not accidentally confirm the continue prompt.
            return Input.anyKey && (!Main.Multiplayer.NetworkManager.IsConnected || !Input.GetKey(KeyCode.Tab));
        }

        private static List<Graphic> HideBlackBackdrops(CanvasGroup group)
        {
            List<Graphic> hidden = new();
            if (group == null)
                return hidden;

            RectTransform root = group.GetComponent<RectTransform>();
            if (root == null)
                return hidden;

            Rect rootRect = root.rect;
            foreach (Graphic graphic in group.GetComponentsInChildren<Graphic>(true))
            {
                if (graphic == null || !graphic.enabled)
                    continue;

                Rect rect = graphic.rectTransform.rect;
                bool fullScreen = rect.width >= rootRect.width * 0.8f && rect.height >= rootRect.height * 0.8f;
                if (!fullScreen)
                    continue;

                Color color = graphic.color;
                bool black = color.r < 0.16f && color.g < 0.16f && color.b < 0.16f && color.a > 0.25f;
                string graphicName = graphic.gameObject.name.ToLowerInvariant();
                Image image = graphic as Image;
                string spriteName = image != null && image.sprite != null
                    ? image.sprite.name.ToLowerInvariant()
                    : string.Empty;
                bool namedBackdrop = graphicName.Contains("background") || graphicName.Contains("black") ||
                    graphicName == "bg" || spriteName.Contains("background") || spriteName.Contains("black");

                if (!black && !namedBackdrop)
                    continue;

                graphic.enabled = false;
                hidden.Add(graphic);
                ModLog.Info($"Hid death-screen backdrop graphic: {graphic.gameObject.name}");
            }

            return hidden;
        }

        private static void InvokeWidgetMethod(DeadScreenWidget widget, string methodName)
        {
            AccessTools.Method(typeof(DeadScreenWidget), methodName)?.Invoke(widget, null);
        }

        private static void CompleteRespawn(DeadScreenWidget widget, int id,
            RectTransform promptTransform, Vector2 originalPromptPosition)
        {
            InvokeWidgetMethod(widget, "StopReverb");
            InvokeWidgetMethod(widget, "HideAll");
            Main.Multiplayer.SpectatorCameraManager.EndSpectating();
            var player = Core.Logic?.Penitent;
            if (player != null && player.Dead)
            {
                ModLog.Info($"[CoopDeath] Calling native respawn from {Core.LevelManager?.currentLevel?.LevelName}");
                player.Respawn();
            }
            if (promptTransform != null)
                promptTransform.anchoredPosition = originalPromptPosition;
            ActiveSpectatorScreens.Remove(id);
        }
    }
}
