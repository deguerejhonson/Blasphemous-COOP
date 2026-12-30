using Blasphemous.ModdingAPI;
using Blasphemous.ModdingAPI.Localization;
using Framework.FrameworkCore;
using Framework.Inventory;
using Framework.Managers;
using Blasphemous.Multiplayer.Client.ProgressSync;
using Blasphemous.Multiplayer.Client.Players;
using Gameplay.UI.Others.Buttons;
using HarmonyLib;
using Gameplay.UI.Others.UIGameLogic;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace Blasphemous.Multiplayer.Client.Notifications
{
    public class NotificationManager
    {
        private const int MAX_LINES = 4;
        private const int LINE_HEIGHT = 20;
        private const float SpectatorHintDuration = 15f;

        // Created UI
        private RectTransform messageBox;
        private Text[] textLines;
        private Text notificationTemplate;
        private Color notificationColor = new Color32(237, 194, 87, 255);
        private static readonly System.Reflection.FieldInfo NativeButtonText = AccessTools.Field(typeof(MenuButton), "buttonText");
        private static readonly System.Reflection.FieldInfo NativeHighlightColor = AccessTools.Field(typeof(MenuButton), "textColorHighlighted");
        private Text bossWaitText;
        private RectTransform uiRoot;
        private float bossWaitTimeLeft;

        // Current message status
        private readonly List<NotificationLine> currentMessages = new ();
        private float spectatorHintUntil;
        private bool SpectatorHintVisible => Time.unscaledTime < spectatorHintUntil;

        internal void SetSpectatorHint(bool visible) =>
            spectatorHintUntil = visible ? Time.unscaledTime + SpectatorHintDuration : 0f;

        // Add a new notification to the list
        public void DisplayNotification(string notification)
        {
            ModLog.Info("Notification: " + notification);

            // Add new line to list
            NotificationLine line = new NotificationLine(notification, Main.Multiplayer.config.notificationDisplaySeconds);
            if (SpectatorHintVisible)
                line.VerticalOffset = LINE_HEIGHT;
            currentMessages.Insert(0, line);

            // Remove first one if overfull
            if (currentMessages.Count > MAX_LINES)
                currentMessages.RemoveAt(currentMessages.Count - 1);
        }

        public void DisplayBossWaitNotification(string notification)
        {
            var bossSync = Main.Multiplayer.BossSyncManager;
            if (bossSync != null && (bossSync.HasStartedBossPresentationInCurrentScene || bossSync.GuestHasHostCombatSignal))
            {
                HideBossWaitNotification();
                return;
            }
            if (bossWaitText != null && bossWaitText.gameObject.activeSelf && bossWaitText.text == notification)
            {
                bossWaitTimeLeft = 1.5f;
                return;
            }
            ModLog.Info("Boss wait notification: " + notification);
            if (bossWaitText == null)
                CreateBossWaitUI();

            if (bossWaitText == null)
                return;

            bossWaitText.text = notification;
            bossWaitText.color = notificationColor;
            ApplyPixelTextRelief(bossWaitText);
            bossWaitText.gameObject.SetActive(true);
            bossWaitTimeLeft = 1.5f;
            UpdateBossWaitLayout();
        }

        public void HideBossWaitNotification()
        {
            bossWaitTimeLeft = 0;
            if (bossWaitText != null)
                bossWaitText.gameObject.SetActive(false);
        }

        // Add a new notification for a progress update, but calculate it first
        public void DisplayProgressNotification(string playerName, ProgressUpdate progress)
        {
            string notification = Main.Multiplayer.ProgressManager.GetProgressNotification(progress);

            if (notification != null)
                DisplayNotification($"{playerName} {notification}");
        }

        // Update the order, text, and fade of all notification lines and box size
        public void Update()
        {
            if (bossWaitText != null && bossWaitText.gameObject.activeSelf)
            {
                bossWaitTimeLeft -= Time.unscaledDeltaTime;
                if (bossWaitTimeLeft <= 0)
                    bossWaitText.gameObject.SetActive(false);
                else
                    UpdateBossWaitLayout();
            }

            if (messageBox == null)
                return;

            // Remove expired messages before assigning them to display rows.
            for (int i = currentMessages.Count - 1; i >= 0; i--)
            {
                currentMessages[i].SubtractTime(Time.unscaledDeltaTime);
                if (currentMessages[i].TimeLeft <= 0f)
                    currentMessages.RemoveAt(i);
            }

            float fadeDuration = Main.Multiplayer.config.notificationDisplaySeconds / 2f;
            int firstMessage = SpectatorHintVisible ? 1 : 0;
            if (firstMessage != 0)
            {
                float remaining = spectatorHintUntil - Time.unscaledTime;
                float opacity = fadeDuration > 0f ? Mathf.Clamp01(remaining / fadeDuration) : 1f;
                RenderLine(textLines[0], "Tab Deathcam", 0f, opacity);
            }
            for (int row = firstMessage; row < textLines.Length; row++)
            {
                Text label = textLines[row];
                int i = row - firstMessage;
                if (i >= currentMessages.Count)
                {
                    label.text = string.Empty;
                    continue;
                }

                NotificationLine message = currentMessages[i];
                if (firstMessage != 0)
                    message.VerticalOffset = Mathf.Max(LINE_HEIGHT, message.VerticalOffset);
                message.VerticalOffset = Mathf.MoveTowards(message.VerticalOffset, row * LINE_HEIGHT, Time.unscaledDeltaTime * 105f);
                float opacity = fadeDuration > 0f ? Mathf.Clamp01(message.TimeLeft / fadeDuration) : 1f;
                RenderLine(label, message.Text, message.VerticalOffset, opacity);
            }

        }

        private void RenderLine(Text label, string message, float offset, float opacity)
        {
            if (label.text != message)
            {
                label.font = PlayerNameFont.ForText(notificationTemplate, message);
                label.material = notificationTemplate != null && label.font == notificationTemplate.font
                    ? notificationTemplate.material : null;
                label.text = message;
            }
            label.rectTransform.anchoredPosition = new Vector2(-12f, 12f + offset);
            label.color = new Color(notificationColor.r, notificationColor.g, notificationColor.b, notificationColor.a * opacity);
        }

        public void LevelLoaded()
        {
            if (messageBox == null)
                CreateUI();
        }

        // Create text background & lines
        private void CreateUI()
        {
            ModLog.Info("Creating new message box!");

            // Find canvas parent
            Transform parent = null;
            foreach (Canvas c in Object.FindObjectsOfType<Canvas>())
            {
                if (c.name == "Game UI")
                {
                    parent = c.transform;
                    break;
                }
            }
            if (parent == null)
                return;
            uiRoot = parent as RectTransform;

            // Find text object
            GameObject textObject = null;
            foreach (PlayerPurgePoints purge in Object.FindObjectsOfType<PlayerPurgePoints>())
            {
                if (purge.name == "PurgePoints")
                {
                    textObject = purge.transform.GetChild(1).gameObject;
                    break;
                }
            }
            if (textObject == null)
                return;

            SelectNotificationStyle(textObject.GetComponent<Text>());

            var obj = new GameObject("Co-op notifications", typeof(RectTransform));
            messageBox = obj.GetComponent<RectTransform>();
            messageBox.SetParent(parent, false);
            SetBottomRight(messageBox);
            messageBox.sizeDelta = Vector2.zero;

            textLines = new Text[MAX_LINES];
            for (int i = 0; i < MAX_LINES; i++)
            {
                Text line = new GameObject("Co-op notification", typeof(RectTransform), typeof(Text)).GetComponent<Text>();
                line.rectTransform.SetParent(messageBox, false);
                SetBottomRight(line.rectTransform);
                line.rectTransform.sizeDelta = new Vector2(320f, LINE_HEIGHT);
                line.font = notificationTemplate != null && notificationTemplate.font != null
                    ? notificationTemplate.font : PlayerNameFont.Fallback;
                line.material = notificationTemplate != null && line.font == notificationTemplate.font
                    ? notificationTemplate.material : null;
                line.fontSize = notificationTemplate != null ? notificationTemplate.fontSize : 14;
                line.raycastTarget = false;
                line.supportRichText = false;
                line.horizontalOverflow = HorizontalWrapMode.Overflow;
                line.verticalOverflow = VerticalWrapMode.Overflow;
                line.alignment = TextAnchor.LowerRight;
                ApplyPixelTextRelief(line);
                textLines[i] = line;
            }

            CreateBossWaitText(parent, textObject);
        }

        private void SelectNotificationStyle(Text fallback)
        {
            if (notificationTemplate != null && notificationTemplate.font != null)
                return;

            notificationTemplate = fallback;
            foreach (var button in Resources.FindObjectsOfTypeAll<MenuButton>())
            {
                if (!(NativeButtonText?.GetValue(button) is Text nativeText) || nativeText.font == null)
                    continue;
                notificationTemplate = nativeText;
                if (NativeHighlightColor?.GetValue(button) is Color nativeColor && nativeColor.a > 0.5f &&
                    nativeColor.r >= nativeColor.g && nativeColor.g > 0.45f && nativeColor.g > nativeColor.b * 1.15f)
                {
                    notificationColor = nativeColor;
                    break;
                }
            }
        }

        private static void SetBottomRight(RectTransform rect)
        {
            var anchor = new Vector2(1f, 0f);
            rect.anchorMin = rect.anchorMax = rect.pivot = anchor;
            rect.anchoredPosition = Vector2.zero;
        }

        private void CreateBossWaitUI()
        {
            Transform parent = null;
            foreach (Canvas canvas in Object.FindObjectsOfType<Canvas>())
            {
                if (canvas.name == "Game UI")
                {
                    parent = canvas.transform;
                    uiRoot = canvas.transform as RectTransform;
                    break;
                }
            }
            if (parent == null)
                return;

            GameObject textObject = null;
            foreach (PlayerPurgePoints purge in Object.FindObjectsOfType<PlayerPurgePoints>())
            {
                if (purge.name == "PurgePoints")
                {
                    textObject = purge.transform.GetChild(1).gameObject;
                    break;
                }
            }
            if (textObject != null)
                CreateBossWaitText(parent, textObject);
        }

        private void CreateBossWaitText(Transform parent, GameObject textObject)
        {
            if (bossWaitText != null || textObject == null)
                return;

            GameObject text = Object.Instantiate(textObject, parent);
            text.name = "Boss wait message";
            Image background = text.GetComponent<Image>();
            if (background != null)
                Object.Destroy(background);

            bossWaitText = text.GetComponent<Text>();
            if (bossWaitText == null)
            {
                Object.Destroy(text);
                return;
            }

            SelectNotificationStyle(bossWaitText);
            if (notificationTemplate != null && notificationTemplate.font != null)
            {
                bossWaitText.font = notificationTemplate.font;
                bossWaitText.material = notificationTemplate.material;
            }

            RectTransform rect = bossWaitText.rectTransform;
            rect.anchorMin = new Vector2(0.05f, 0.915f);
            rect.anchorMax = new Vector2(0.95f, 0.965f);
            rect.offsetMin = Vector2.zero;
            rect.offsetMax = Vector2.zero;
            bossWaitText.alignment = TextAnchor.MiddleCenter;
            bossWaitText.horizontalOverflow = HorizontalWrapMode.Wrap;
            bossWaitText.verticalOverflow = VerticalWrapMode.Overflow;
            bossWaitText.resizeTextForBestFit = true;
            bossWaitText.resizeTextMinSize = 6;
            bossWaitText.resizeTextMaxSize = 18;
            bossWaitText.fontSize = 18;
            bossWaitText.color = notificationColor;
            ApplyPixelTextRelief(bossWaitText);
            bossWaitText.raycastTarget = false;
            bossWaitText.text = string.Empty;
            text.SetActive(false);
            UpdateBossWaitLayout();
        }

        // The game’s pixel lettering uses a dark, slightly offset edge to stay
        // legible over bright scenes. Recreate that treatment without a panel.
        private static void ApplyPixelTextRelief(Text text)
        {
            if (text == null)
                return;

            Color edge = new Color32(73, 42, 35, 245);
            Outline outline = text.GetComponent<Outline>();
            if (outline == null)
                outline = text.gameObject.AddComponent<Outline>();
            outline.effectColor = edge;
            outline.effectDistance = new Vector2(2, -2);
            outline.useGraphicAlpha = true;
        }

        private void UpdateBossWaitLayout()
        {
            if (bossWaitText == null || uiRoot == null)
                return;

            bossWaitText.resizeTextMaxSize = Mathf.Clamp(Mathf.RoundToInt(uiRoot.rect.height * 0.018f), 8, 24);
        }
    }

    internal static class NotificationText
    {
        private static readonly System.Reflection.FieldInfo Translations =
            AccessTools.Field(typeof(LocalizationHandler), "_textByLanguage");
        private static readonly System.Reflection.FieldInfo InventoryTranslations =
            AccessTools.Field(typeof(InventoryManager), "language");

        internal static string English(string key)
        {
            var localizer = Main.Multiplayer.LocalizationHandler;
            if (Translations?.GetValue(localizer) is Dictionary<string, Dictionary<string, string>> languages &&
                languages.TryGetValue("en", out var english) && english.TryGetValue(key, out string text))
                return text;
            return localizer.Localize(key);
        }

        internal static string EnglishCaption(BaseInventoryObject item) =>
            EnglishCaption(item.GetBaseTranslationID(), item.caption);

        internal static string EnglishCaption(UnlockableSkill skill) =>
            EnglishCaption(skill.GetBaseTranslationID(), skill.caption);

        private static string EnglishCaption(string id, string fallback)
        {
            string term = id + "_CAPTION";
            var inventory = Core.InventoryManager;
            if (inventory != null && InventoryTranslations?.GetValue(inventory) is I2.Loc.LanguageSource source &&
                source.TryGetTranslation(term, out string text, "English") && !string.IsNullOrEmpty(text))
                return text;
            return I2.Loc.LocalizationManager.GetTranslation(term, true, 0, true, false, null, "English") ?? fallback;
        }
    }
}
