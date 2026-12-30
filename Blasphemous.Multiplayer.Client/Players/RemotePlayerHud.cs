using Blasphemous.Multiplayer.Common;
using Framework.Managers;
using Gameplay.UI;
using Gameplay.UI.Others.MenuLogic;
using HarmonyLib;
using System.Collections.Generic;
using Gameplay.UI.Widgets;
using UnityEngine;
using UnityEngine.UI;

namespace Blasphemous.Multiplayer.Client.Players;

internal sealed class RemotePlayerHud : MonoBehaviour
{
    private readonly NativeHealthBarSprites bars = new();
    private GameplayWidget gameplayHud;
    private Canvas fixedNamesCanvas;
    private readonly List<Text> fixedNames = new();
    private GUIStyle pingStyle;
    private readonly List<PlayerStatus> offscreenPlayers = new();
    private static readonly System.Reflection.FieldInfo BlockingWidgets =
        AccessTools.Field(typeof(UIController), "allUIBLockingWidgets");
    private static int menuCheckFrame = -1;
    private static bool blockingWidgetOpen;

    internal static bool IsMenuOpen
    {
        get
        {
            var ui = UIController.instance;
            if (Core.Logic?.IsPaused == true || Core.Input?.HasBlocker("MULTIPLAYER") == true)
                return true;
            if (ui == null)
                return false;
            if (ui.IsShowingMenu || ui.IsShowingInventory || ui.IsShowingPopUp())
                return true;

            if (menuCheckFrame != Time.frameCount)
            {
                menuCheckFrame = Time.frameCount;
                blockingWidgetOpen = false;
                if (BlockingWidgets?.GetValue(ui) is List<BasicUIBlockingWidget> widgets)
                    foreach (var widget in widgets)
                        if (widget != null && widget.IsActive())
                        {
                            blockingWidgetOpen = true;
                            break;
                        }
            }
            return blockingWidgetOpen;
        }
    }

    private void OnGUI()
    {
        if (Event.current.type != EventType.Repaint)
            return;

        if (fixedNamesCanvas != null)
        {
            fixedNamesCanvas.enabled = false;
            foreach (Text label in fixedNames)
                label.enabled = false;
        }
        var multiplayer = Main.Multiplayer;
        if (!multiplayer.CurrentlyInLevel || !multiplayer.NetworkManager.IsConnected || IsMenuOpen)
            return;

        Camera camera = Camera.main;
        if (camera == null)
            return;

        var players = multiplayer.OtherPlayerManager.AllActivePlayers;
        if (players.Count == 0 && offscreenPlayers.Count == 0)
            return;

        if (gameplayHud == null)
            gameplayHud = FindObjectOfType<GameplayWidget>();
        if (gameplayHud == null || !gameplayHud.gameObject.activeInHierarchy)
            return;

        if (pingStyle == null)
            pingStyle = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleRight, padding = new RectOffset() };
        // The gameplay camera can render into a smaller texture that fills the screen.
        var screen = new Rect(0, 0, Screen.width, Screen.height);
        float scale = GetScale();
        pingStyle.fontSize = Mathf.RoundToInt(11.2f * scale);

        foreach (OtherPlayerScript player in players)
        {
            if (player == null || player.PortalHudHidden || !player.HealthPercent.HasValue)
                continue;

            float health = player.HealthPercent.Value / 100f;
            Vector3 position = player.VisualRoot.position;
            if (IsOnScreen(camera.WorldToViewportPoint(position + Vector3.up)))
            {
                Vector3 head = camera.WorldToViewportPoint(position + Vector3.up * 2.75f);
                Vector2 point = ToGuiPoint(head, screen);
                float x = Mathf.Clamp(point.x, screen.xMin + 54f * scale, screen.xMax - 54f * scale);
                float y = Mathf.Clamp(point.y, screen.yMin + 23f * scale, screen.yMax - 12f * scale);
                var bar = new Rect(x - 49f * scale, y, 98f * scale, 11f * scale);
                bars.Draw(bar, health);
                string ping = FormatPing(player.Ping);
                float pingWidth = pingStyle.CalcSize(new GUIContent(ping)).x;
                float gap = 4f * scale;
                float pingX = bar.xMax + gap + pingWidth <= screen.xMax
                    ? bar.xMax + gap : bar.xMin - gap - pingWidth;
                DrawPing(new Rect(pingX, y - 5f * scale, pingWidth, 21f * scale), player.Ping, ping);
            }
        }

        int offscreenRow = 0;
        foreach (PlayerStatus player in offscreenPlayers)
        {
            var avatar = multiplayer.OtherPlayerManager.FindActivePlayer(player.Name, logMissing: false);
            if (!ShouldListOffscreen(player, avatar, camera))
                continue;

            float rowX = screen.xMin + 30f * scale;
            float barY = screen.yMin + (167f + offscreenRow * 46f) * scale;
            float barWidth = 142f * scale;
            string ping = FormatPing(player.Ping);
            float pingWidth = pingStyle.CalcSize(new GUIContent(ping)).x;
            float nameX = rowX + 5f * scale;
            float labelY = barY - 22f * scale;
            float gap = 6f * scale;
            float nameWidth = Mathf.Max(1f, barWidth - (nameX - rowX) - gap - pingWidth);
            float drawnNameWidth = DrawFixedName(new Rect(nameX, labelY, nameWidth, 21f * scale),
                player, offscreenRow++, scale);
            DrawPing(new Rect(nameX + drawnNameWidth + gap, labelY, pingWidth, 21f * scale), player.Ping, ping);
            bars.Draw(new Rect(rowX, barY, barWidth, 10f * scale), player.HealthPercent.Value / 100f);
            if (avatar != null)
            {
                Vector3 target = camera.WorldToViewportPoint(avatar.VisualRoot.position + Vector3.up);
                Vector2 direction = ToGuiPoint(target, screen) - screen.center;
                DrawIndicator(target.z > 0f ? direction : -direction, screen, player.NameColor, scale);
            }
            else if (multiplayer.MapManager.TryGetDirectionToPlayer(player, out Vector2 direction))
                DrawIndicator(direction, screen, player.NameColor, scale);
        }
    }

    internal static bool IsOnScreen(Vector3 viewport) => viewport.z > 0f &&
        viewport.x >= 0f && viewport.x <= 1f && viewport.y >= 0f && viewport.y <= 1f;

    private static float GetScale() => Mathf.Clamp(Screen.height / 720f, 0.65f, 4f);

    private static Vector2 ToGuiPoint(Vector3 viewport, Rect screen) =>
        new Vector2(screen.x + viewport.x * screen.width, screen.y + (1f - viewport.y) * screen.height);

    private float DrawFixedName(Rect rect, PlayerStatus player, int row, float scale)
    {
        if (fixedNamesCanvas == null)
        {
            var root = new GameObject("Fixed player names", typeof(RectTransform), typeof(Canvas));
            root.transform.SetParent(transform, false);
            fixedNamesCanvas = root.GetComponent<Canvas>();
            fixedNamesCanvas.renderMode = RenderMode.ScreenSpaceOverlay;
            fixedNamesCanvas.sortingOrder = 100;
        }

        if (row == fixedNames.Count)
        {
            var item = new GameObject("Player name", typeof(RectTransform), typeof(Text), typeof(Outline));
            item.transform.SetParent(fixedNamesCanvas.transform, false);
            fixedNames.Add(item.GetComponent<Text>());
        }

        fixedNamesCanvas.enabled = true;
        Text label = fixedNames[row];
        Text template = UnityReferences.TextObject?.GetComponent<Text>();
        label.font = PlayerNameFont.ForText(template, player.Name);
        label.material = template != null && label.font == template.font ? template.material : null;
        label.enabled = true;
        label.raycastTarget = false;
        label.supportRichText = false;
        label.alignment = TextAnchor.MiddleLeft;
        label.horizontalOverflow = HorizontalWrapMode.Overflow;
        label.verticalOverflow = VerticalWrapMode.Overflow;
        bool rgb = player.NameColor == Protocol.SupremeColorIndex;
        label.color = rgb ? Color.white : PlayerNameColors.Get(player.NameColor);
        SupremeRgbEffect.Apply(label, rgb);
        label.text = player.Name;
        label.fontSize = label.font.dynamic ? Mathf.RoundToInt(18f * scale) : Mathf.Max(1, template.fontSize);
        float glyphScale = label.font.dynamic ? 1f : 1.65f * scale;
        float preferredWidth = label.preferredWidth;
        glyphScale = Mathf.Min(glyphScale, rect.width / Mathf.Max(1f, preferredWidth));
        label.GetComponent<Outline>().effectColor = PlayerNameColors.Outline(label.color);

        var placement = label.rectTransform;
        placement.anchorMin = placement.anchorMax = new Vector2(0f, 1f);
        placement.pivot = new Vector2(0f, 1f);
        placement.anchoredPosition = new Vector2(rect.x, -rect.y);
        placement.sizeDelta = rect.size / glyphScale;
        placement.localScale = new Vector3(glyphScale, glyphScale, 1f);
        return preferredWidth * glyphScale;
    }
    private static string FormatPing(ushort ping) => $"{ping}ms";

    private void DrawPing(Rect rect, ushort ping, string label)
    {
        pingStyle.normal.textColor = ping <= 100 ? new Color32(16, 151, 72, 255)
            : ping <= 500 ? new Color32(255, 231, 51, 255)
            : new Color32(237, 41, 56, 255);
        GUI.Label(rect, label, pingStyle);
    }

    internal static float IndicatorRadius(float scale) => 25f * scale;

    internal static Vector2 IndicatorCenter(Vector2 direction, Rect screen, float scale)
    {
        float margin = IndicatorRadius(scale);
        float travel = 1f / Mathf.Max(
            Mathf.Abs(direction.x) / Mathf.Max(1f, screen.width * 0.5f - margin),
            Mathf.Abs(direction.y) / Mathf.Max(1f, screen.height * 0.5f - margin));
        return screen.center + direction * travel;
    }

    internal static void DrawIndicator(Vector2 direction, Rect screen, byte color, float scale)
    {
        if (direction.sqrMagnitude >= 0.001f)
            DrawIndicator(direction, IndicatorCenter(direction, screen, scale), color, scale);
    }

    internal static void DrawIndicator(Vector2 direction, Vector2 center, byte color, float scale)
    {
        float size = 33f * scale;
        float arrowScale = 0.72f * scale;
        PenitentHudIcon.Draw(new Rect(center.x - size * 0.5f, center.y - size * 0.5f, size, size), color);

        Color arrowColor = color == Protocol.SupremeColorIndex
            ? SupremeRgbEffect.Sample(SupremeRgbEffect.Phase) : PlayerNameColors.Get(color);
        Matrix4x4 previousMatrix = GUI.matrix;
        Vector2 tip = center + direction.normalized * (size * 0.5f + 8f * arrowScale);
        GUIUtility.RotateAroundPivot(Mathf.Atan2(direction.y, direction.x) * Mathf.Rad2Deg, tip);
        for (int step = 0; step < 5; step++)
        {
            float halfHeight = (5f - step) * arrowScale;
            Fill(new Rect(tip.x + (step - 4) * arrowScale, tip.y - halfHeight, arrowScale, 2f * halfHeight),
                PlayerNameColors.Outline(arrowColor));
            Fill(new Rect(tip.x + (step - 4) * arrowScale, tip.y - halfHeight + arrowScale, arrowScale, 2f * (halfHeight - arrowScale)),
                arrowColor);
        }
        GUI.matrix = previousMatrix;
    }

    internal static void Fill(Rect rect, Color color)
    {
        Color previous = GUI.color;
        GUI.color = color;
        GUI.DrawTexture(rect, Texture2D.whiteTexture);
        GUI.color = previous;
    }

    private static bool ShouldListOffscreen(PlayerStatus player, OtherPlayerScript avatar, Camera camera)
    {
        if (!player.HealthPercent.HasValue)
            return false;
        if (avatar != null)
            return avatar.isActiveAndEnabled && !avatar.PortalHudHidden &&
                !IsOnScreen(camera.WorldToViewportPoint(avatar.VisualRoot.position + Vector3.up));
        var multiplayer = Main.Multiplayer;
        return player.Team == multiplayer.PlayerTeam || multiplayer.config.showOtherTeamOnMap;
    }

    private void LateUpdate()
    {
        var multiplayer = Main.Multiplayer;
        Camera camera = Camera.main;
        if (!multiplayer.CurrentlyInLevel || !multiplayer.NetworkManager.IsConnected || camera == null)
        {
            offscreenPlayers.Clear();
            return;
        }

        var players = multiplayer.OtherPlayerManager;
        var connected = players.AllConnectedPlayers;
        offscreenPlayers.RemoveAll(player => !connected.Contains(player) ||
            !ShouldListOffscreen(player, players.FindActivePlayer(player.Name, logMissing: false), camera));
        foreach (var player in connected)
            if (ShouldListOffscreen(player, players.FindActivePlayer(player.Name, logMissing: false), camera) && !offscreenPlayers.Contains(player))
                offscreenPlayers.Add(player);

        if (gameplayHud != null)
            bars.Update();
    }

    private void OnDestroy() => PenitentHudIcon.Dispose();
}

