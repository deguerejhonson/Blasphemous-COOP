using Blasphemous.ModdingAPI;
using Blasphemous.ModdingAPI.Helpers;
using Blasphemous.Multiplayer.Client.InputValidation;
using Blasphemous.Multiplayer.Client.Players;
using Blasphemous.Multiplayer.Common;
using Blasphemous.Multiplayer.Common.Enums;
using Framework.Managers;
using Gameplay.UI.Others.Buttons;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;
using LayoutItem = Blasphemous.Multiplayer.Client.Network.MultiplayerMenuLayout.Item;

namespace Blasphemous.Multiplayer.Client.Network;

/// <summary>
/// Controls all GUI windows on screen
/// </summary>
public class ConnectionDisplay : MonoBehaviour
{
    private readonly IValidator _validator;
    private readonly ISanitizer _sanitizer;

    private bool _attemptingConnection = false;
    private bool _firstShowing = true;
    private bool _waitingForInvite;
    private bool _passwordHidden = true;
    private const string NameControlName = "CoopName";
    private const string PasswordControlName = "CoopPassword";

    private ConnectionInfo _connection = new();

    private bool _open;
    internal bool EditorShortcutEnabled { get; set; }
    private float _slide;
    private readonly MultiplayerMenuBirds _birds = new();
    private MultiplayerMenuRoots _roots;
    private MultiplayerMenuLayout _layout;
    private bool _clearFieldFocus;
    private bool _rootSoundActive;
    private FMOD.Studio.EventInstance _rootSound;
    private float _rootMotionStarted;
    private GUIStyle _field;
    private TextGenerator _fieldMeasure;
    private int _nameScrollStart;
    private int _passwordScrollStart;
    private GUIStyle _button;
    private readonly MultiplayerMenuArt _menuArt = new();
    private Image _cherub;
    private float _cherubFacing = 1f;
    private float _cherubTargetFacing = 1f;
    private float _cherubTilt;
    private float _cherubTiltVelocity;
    private Sprite _portraitLock;
    private float _nextLockSearch;

    private readonly List<Text> _nativeLabels = new();
    private Canvas _textCanvas;
    private RectTransform _panelTransform;
    private readonly List<AssetGroup> _assetGroups = new();
    private int _assetCount;
    private AssetGroup _activeAsset;
    private LayoutItem? _activeItem;
    private readonly List<RawImage> _nativeArt = new();
    private int _artCount;
    private Text _textTemplate;
    private int _labelCount;
    private bool _artPreloaded;
    private string _selectionSound;
    private string _clickSound;
    private string _hoveredControl;
    private string _nextHoveredControl;
    private LayoutItem _nextHoveredItem;
    private LayoutItem _hoveredItem;
    private readonly List<PendingSound> _pendingSounds = new();
    private readonly List<LimitedSound> _limitedSounds = new();
    private static readonly System.Reflection.FieldInfo NativeButtonText = AccessTools.Field(typeof(MenuButton), "buttonText");
    private static readonly System.Reflection.FieldInfo NativeMoveAudio = AccessTools.Field(typeof(MenuButton), "OnMoveAudio");
    private static readonly System.Reflection.FieldInfo NativeClickAudio = AccessTools.Field(typeof(MenuButton), "OnClickAudio");
    private static readonly System.Reflection.FieldInfo NativeBossRushLock =
        AccessTools.Field(typeof(BossRushButton), "LockedImage");
    private const float PanelWidth = MultiplayerMenuArt.Width;
    private const float PanelHeight = MultiplayerMenuArt.Height;
    private static readonly Color32 FieldFill = new(17, 11, 9, 92);
    private static readonly Color32 FieldText = new(222, 204, 159, 255);
    private const int FieldPadding = 8;
    private static readonly Rect LeftAction = new Rect(122f, 418f, 186f, 46f);
    private static readonly Rect HostAction = new Rect(112f, 418f, 186f, 46f);
    private static readonly Rect RightAction = new Rect(329f, 418f, 186f, 46f);
    private static readonly Rect CenterAction = new Rect(220f, 418f, 180f, 42f);
    private static readonly Rect CancelInviteAction = new Rect(394f, 418f, 154f, 42f);
    private static readonly Rect CloseAction = new Rect(514f, 11f, 42f, 42f);

    private sealed class AssetGroup
    {
        internal readonly RectTransform Transform;
        internal readonly CanvasGroup Opacity;
        internal AssetGroup Inner;
        internal RectTransform Content;
        internal Vector2 Pivot;
        internal int Depth;
        internal int ChildIndex;

        internal AssetGroup(RectTransform parent)
        {
            var root = new GameObject("Menu element", typeof(RectTransform), typeof(CanvasGroup));
            Transform = root.GetComponent<RectTransform>();
            Transform.SetParent(parent, false);
            Transform.anchorMin = Transform.anchorMax = Transform.pivot = new Vector2(0f, 1f);
            Transform.sizeDelta = Vector2.zero;
            Opacity = root.GetComponent<CanvasGroup>();
            Content = Transform;
        }
    }

    private readonly struct AssetScope : System.IDisposable
    {
        private readonly ConnectionDisplay _panel;
        private readonly Matrix4x4 _matrix;
        private readonly bool _enabled;
        private readonly AssetGroup _group;
        private readonly LayoutItem? _item;

        internal AssetScope(ConnectionDisplay panel, LayoutItem item, Rect bounds, int depth,
            LayoutItem? parent = null, Rect parentBounds = default)
        {
            _panel = panel;
            _matrix = GUI.matrix;
            _enabled = GUI.enabled;
            _group = panel._activeAsset;
            _item = panel._activeItem;
            panel._activeItem = item;
            var settings = panel._layout.Effects(item);
            Matrix4x4 parentMatrix = parent.HasValue ? panel._layout.AssetMatrix(parent.Value, parentBounds.center) : Matrix4x4.identity;
            GUI.matrix = _matrix * parentMatrix * panel._layout.AssetMatrix(item, bounds.center);
            GUI.enabled = _enabled && settings.Opacity > 0f &&
                (!parent.HasValue || panel._layout.Effects(parent.Value).Opacity > 0f);
            if (Event.current.type == EventType.Repaint)
                panel._activeAsset = panel.GetAssetGroup(item, bounds, depth, parent, parentBounds, parentMatrix);
        }

        public void Dispose()
        {
            GUI.matrix = _matrix;
            GUI.enabled = _enabled;
            _panel._activeAsset = _group;
            _panel._activeItem = _item;
        }
    }

    private readonly struct PendingSound
    {
        internal readonly MultiplayerMenuAssetSettings.Sound Sound;
        internal readonly float DueAt;
        internal readonly string Hover;
        internal readonly LayoutItem Item;

        internal PendingSound(MultiplayerMenuAssetSettings.Sound sound, float dueAt, string hover, LayoutItem item)
        {
            Sound = sound;
            DueAt = dueAt;
            Hover = hover;
            Item = item;
        }
    }

    private readonly struct LimitedSound
    {
        internal readonly FMOD.Studio.EventInstance Instance;
        internal readonly float StopAt;

        internal LimitedSound(FMOD.Studio.EventInstance instance, float stopAt)
        {
            Instance = instance;
            StopAt = stopAt;
        }
    }

    public ConnectionDisplay()
    {
        var sv = new StandardValidator();
        _validator = sv;
        _sanitizer = sv;
    }

    private void SetOpenStatus(bool open)
    {
        if (_open == open)
            return;

        _open = open;
        _rootMotionStarted = Time.unscaledTime;
        _birds.SetOpen(open);
        Core.Input?.SetBlocker("MULTIPLAYER", open);
        if (!open)
        {
            _passwordHidden = true;
            _layout.SetEditing(false);
            _clearFieldFocus = true;
        }
    }

    private void Awake()
    {
        _roots = new MultiplayerMenuRoots(Main.Instance.Config);
        _layout = new MultiplayerMenuLayout(Main.Instance.Config, _roots);
        _layout.TestSound = sound => PlayMenuSound(sound);
        _menuArt.Layout = _layout;
        _birds.Layout = _layout;
    }

    private MultiplayerMenuLayout.Screen CurrentScreen => Main.Multiplayer.NetworkManager.IsConnected
        ? (Main.Multiplayer.SteamSessionManager.IsHost ? MultiplayerMenuLayout.Screen.Host : MultiplayerMenuLayout.Screen.Guest)
        : (_attemptingConnection ? MultiplayerMenuLayout.Screen.Waiting : MultiplayerMenuLayout.Screen.Entry);

    internal bool SetEditor(bool enabled, bool? selectRoots = null)
    {
        if (enabled)
        {
            if (!_open && !Main.Multiplayer.CanStartCoop)
                return false;
            SetOpenStatus(true);
            _passwordHidden = true;
        }
        _layout.SetEditing(enabled, CurrentScreen, selectRoots);
        _clearFieldFocus = true;
        return true;
    }

    private float PanelTopAt(float slide)
    {
        float remaining = 1f - Mathf.SmoothStep(0f, 1f, slide);
        return Mathf.Lerp(MultiplayerMenuArt.TopInset, -PanelHeight, remaining * remaining) + _layout.PanelPosition.y;
    }

    private void Update()
    {
        if (!SceneHelper.GameSceneLoaded)
        {
            _passwordHidden = true;
            if (_open)
            {
                SetOpenStatus(false);
            }
            StopRootSound(false);
            _pendingSounds.Clear();
            StopLimitedSounds(true);
            _slide = 0f;
            _birds.Reset();
            if (_textCanvas != null)
                _textCanvas.enabled = false;
            return;
        }

        if (!_artPreloaded)
        {
            _menuArt.PreloadTextures();
            _artPreloaded = true;
        }

        _birds.Update(Time.unscaledDeltaTime);
        UpdateMenuSounds();

        float target = _open ? 1f : 0f;
        float duration = _roots.Duration * (_open ? 1f : _roots.Retraction);
        _slide = Mathf.MoveTowards(_slide, target, Time.unscaledDeltaTime / duration);
        float delay = _layout.RootSound.Delay;
        float panelTop = PanelTopAt(_open ? _slide - delay / duration : _slide);
        bool elapsed = _open || Time.unscaledTime - _rootMotionStarted >= delay;
        if (_slide != target && elapsed && (MultiplayerMenuArt.RootIsVisible(panelTop, _roots.Left) ||
            MultiplayerMenuArt.RootIsVisible(panelTop, _roots.Right)))
            StartRootSound();
        else
            StopRootSound(true);
    }

    private void StartRootSound()
    {
        if (_rootSoundActive)
            return;

        var player = Core.Logic?.Penitent;
        Vector3 anchor = player != null ? player.transform.position : Vector3.zero;
        _rootSoundActive = true;
        _rootSound = CreateMenuSound(_layout.RootSound, anchor);
        if (_rootSound.isValid())
            _rootSound.start();
    }

    private void StopRootSound(bool allowFade)
    {
        if (!_rootSoundActive)
            return;

        _rootSoundActive = false;
        if (_rootSound.isValid())
        {
            _rootSound.stop(allowFade ? FMOD.Studio.STOP_MODE.ALLOWFADEOUT : FMOD.Studio.STOP_MODE.IMMEDIATE);
            _rootSound.release();
            _rootSound = default;
        }
    }

    private void OnDisable()
    {
        StopRootSound(false);
        _pendingSounds.Clear();
        StopLimitedSounds(true);
        _layout?.SetEditing(false);
        if (_open)
            Core.Input?.SetBlocker("MULTIPLAYER", false);
        _open = false;
        _passwordHidden = true;
        _slide = 0f;
        _birds.Reset();
        if (_textCanvas != null)
            _textCanvas.enabled = false;
    }

    private void OnDestroy() => _menuArt.ReleaseTextures();

    private void OnGUI()
    {
        if (!SceneHelper.GameSceneLoaded)
            return;

        // The debug mod can hide the cursor during gameplay.
        Cursor.visible = true;

        Event e = Event.current;
        if (e.type == EventType.KeyDown && _open && e.keyCode == KeyCode.Escape)
        {
            if (!_layout.CancelValueEdit())
                SetOpenStatus(false);
            e.Use();
        }
        else if (e.type == EventType.KeyDown && e.keyCode == KeyCode.F6)
        {
            if (_open || Main.Multiplayer.CanStartCoop)
                SetOpenStatus(!_open);
            e.Use();
        }
        else if (EditorShortcutEnabled && e.type == EventType.KeyDown && e.keyCode == KeyCode.F8)
        {
            SetEditor(!_open || !_layout.Editing);
            e.Use();
        }
        if (_clearFieldFocus)
        {
            GUI.FocusControl(null);
            _clearFieldFocus = false;
        }

        float scale = Mathf.Min(Screen.height / 864f, Screen.width / (PanelWidth + 24f), 2f);
        float x = (Screen.width - PanelWidth * scale) / 2f + _layout.PanelPosition.x * scale;
        if (_slide <= 0f)
        {
            if (e.type == EventType.Repaint && _birds.Visible)
            {
                PreparePanel(x, 0f, scale);
                if (_cherub != null)
                    _cherub.enabled = false;
                _birds.Draw(_menuArt, 0f, DrawUvArt, DrawAsset);
                HideUnusedGraphics();
            }
            else if (!_birds.Visible && _textCanvas != null)
            {
                _textCanvas.enabled = false;
            }
            _hoveredControl = null;
            return;
        }

        EnsureTheme();
        float y = PanelTopAt(_slide);
        bool editingLayout = _open && _slide >= 1f && _layout.Editing;
        var localMouse = new Vector2((e.mousePosition.x - x) / scale, e.mousePosition.y / scale - y);
        if (editingLayout)
            _layout.HandleInput(e, localMouse);
        if (editingLayout && _layout.ExitRequested)
            SetEditor(false);
        bool previewing = _layout.Editing;
        var screen = previewing ? _layout.Preview : CurrentScreen;
        if (e.type == EventType.Repaint)
        {
            PreparePanel(x, y, scale);
            _layout.BeginDraw();
        }
        _nextHoveredControl = null;
        Matrix4x4 previous = GUI.matrix;
        bool enabled = GUI.enabled;
        GUI.matrix = previous * Matrix4x4.TRS(new Vector3(x, y * scale, 0f),
            Quaternion.identity, new Vector3(scale, scale, 1f));
        try
        {
            GUI.enabled = enabled && _open && !previewing;
            if (e.type == EventType.Repaint)
                DrawRoots(MultiplayerMenuRoots.RootLayer.BehindPanel, y, 0);
            _menuArt.DrawFrame(DrawArt, DrawUvArt, DrawAsset, screen == MultiplayerMenuLayout.Screen.Entry);
            DrawHeading();
            if (e.type == EventType.Repaint)
                UpdateCherub();

            switch (screen)
            {
                case MultiplayerMenuLayout.Screen.Entry:
                    DisplayStart();
                    break;
                case MultiplayerMenuLayout.Screen.Waiting:
                    DisplayMiddle(previewing || _waitingForInvite);
                    break;
                default:
                    DisplayEnd(screen == MultiplayerMenuLayout.Screen.Host);
                    break;
            }
            DrawCloseButton();
        }
        finally
        {
            GUI.matrix = previous;
            GUI.enabled = enabled;
        }
        if (Event.current.type == EventType.Repaint)
        {

            bool hoverChanged = _nextHoveredControl != _hoveredControl || _nextHoveredItem != _hoveredItem;
            _hoveredControl = _nextHoveredControl;
            _hoveredItem = _nextHoveredItem;
            if (hoverChanged && _hoveredControl != null)
                PlayMenuSound(_layout.Sound(_hoveredItem, 0), _hoveredControl, _hoveredItem);
            DrawRoots(MultiplayerMenuRoots.RootLayer.BehindSideBorders, y, 6);
            _menuArt.DrawSides(DrawArt, DrawAsset);
            DrawRoots(MultiplayerMenuRoots.RootLayer.OverFrame, y, 8);
            _birds.Draw(_menuArt, y, DrawUvArt, DrawAsset);
            DrawRoots(MultiplayerMenuRoots.RootLayer.OverBirds, y, 12);
            if (editingLayout && _layout.Editing)
            {
                _layout.DrawEditor(DrawArt, DrawRootEditorLabel, DrawEditorValue, EditorShortcutEnabled);
            }
            HideUnusedGraphics();
        }
    }

    private void PreparePanel(float x, float y, float scale)
    {
        EnsureCanvas();
        var position = new Vector2(x, -y * scale);
        var panelScale = new Vector3(scale, scale, 1f);
        if (_panelTransform.anchoredPosition != position)
            _panelTransform.anchoredPosition = position;
        if (_panelTransform.localScale != panelScale)
            _panelTransform.localScale = panelScale;
        _assetCount = 0;
        _labelCount = 0;
        _artCount = 0;
    }

    private void HideUnusedGraphics()
    {
        for (int i = _artCount; i < _nativeArt.Count; i++)
            _nativeArt[i].gameObject.SetActive(false);
        for (int i = _labelCount; i < _nativeLabels.Count; i++)
            _nativeLabels[i].gameObject.SetActive(false);
        for (int i = _assetCount; i < _assetGroups.Count; i++)
            _assetGroups[i].Transform.gameObject.SetActive(false);
        int sibling = 0;
        // Even depths preserve the original drawing passes. The layer choices sit between them.
        for (int depth = 0; depth <= 13; depth++)
            for (int i = 0; i < _assetCount; i++)
                if (_assetGroups[i].Depth == depth)
                {
                    var group = _assetGroups[i].Transform;
                    if (group.GetSiblingIndex() != sibling)
                        group.SetSiblingIndex(sibling);
                    sibling++;
                }
    }

    private float _nextThemeSearch;

    private void EnsureTheme()
    {
        if (_field == null)
        {
            _field = new GUIStyle(GUI.skin.textField)
            {
                font = PlayerNameFont.Fallback,
                alignment = TextAnchor.MiddleLeft,
                clipping = TextClipping.Clip,
                padding = new RectOffset(FieldPadding, FieldPadding, 0, 0)
            };
            _fieldMeasure = new TextGenerator(33);
            _button = new GUIStyle(GUIStyle.none);
        }

        if ((_textTemplate != null && _selectionSound != null && _clickSound != null) || _nextThemeSearch > Time.realtimeSinceStartup)
            return;

        _nextThemeSearch = Time.realtimeSinceStartup + 1f;
        foreach (var button in Resources.FindObjectsOfTypeAll<MenuButton>())
        {
            if (_textTemplate == null && NativeButtonText?.GetValue(button) is Text text && text.font != null)
                _textTemplate = text;

            string sound = NativeMoveAudio?.GetValue(button) as string;
            if (_selectionSound == null && !string.IsNullOrEmpty(sound))
                _selectionSound = sound;
            string confirm = NativeClickAudio?.GetValue(button) as string;
            if (_clickSound == null && !string.IsNullOrEmpty(confirm))
                _clickSound = confirm;
            if (_textTemplate != null && _selectionSound != null && _clickSound != null)
                break;
        }
        _layout.SetButtonSounds(_selectionSound, _clickSound);
    }

    private void UpdateCherub()
    {
        bool previewing = !_layout.Editing && MultiplayerMenuArt.PreviewEnabled &&
            (!_attemptingConnection || Main.Multiplayer.NetworkManager.IsConnected);
        Rect rect = previewing ? new Rect(238f, 157f, 144f, 144f) : new Rect(240f, 364f, 138f, 138f);
        using var asset = BeginAsset(LayoutItem.Cherub, rect);
        Vector2 mouse = Event.current.mousePosition;
        float now = Time.realtimeSinceStartup;
        var sprite = _menuArt.GetCherubFrame(now);
        if (sprite == null)
        {
            if (_cherub != null)
                _cherub.enabled = false;
            return;
        }

        if (_cherub == null)
        {
            EnsureCanvas();
            var item = new GameObject("Multiplayer flying cherub", typeof(RectTransform), typeof(Image));
            item.transform.SetParent(_panelTransform, false);
            _cherub = item.GetComponent<Image>();
            _cherub.raycastTarget = false;
            _cherub.preserveAspect = true;
        }

        _cherub.sprite = sprite;
        _cherub.enabled = true;
        if (previewing)
        {
            PlaceGraphic(_cherub.rectTransform, new Rect(238f, 157f, 144f, 144f), 1f);
            return;
        }

        Vector2 aim = mouse - rect.center;
        if (Mathf.Abs(aim.x) > 10f)
            _cherubTargetFacing = aim.x > 0f ? 1f : -1f;

        float angle = Mathf.Atan2(-aim.y, Mathf.Max(32f, Mathf.Abs(aim.x))) * Mathf.Rad2Deg;
        const float pitchDown = 2f;
        float targetTilt = Mathf.Clamp(angle - pitchDown, -38f, 38f) * _cherubTargetFacing;
        float delta = Time.unscaledDeltaTime;
        _cherubFacing = Mathf.MoveTowards(_cherubFacing, _cherubTargetFacing, delta * 10f);
        _cherubTilt = Mathf.SmoothDampAngle(_cherubTilt, targetTilt, ref _cherubTiltVelocity, 0.10f, 360f, delta);
        float width = Mathf.Sign(_cherubFacing) * Mathf.Max(0.12f, Mathf.Abs(_cherubFacing));
        PlaceGraphic(_cherub.rectTransform, rect, 1f, width, _cherubTilt, centered: true);
    }

    private void DrawHeading()
    {
        _menuArt.DrawGameTitle(DrawArt, DrawAsset);
        const float titleAngle = 41f;
        var baseline = new Vector2(422f, 84f);
        float radians = titleAngle * Mathf.Deg2Rad;
        var along = new Vector2(Mathf.Cos(radians), -Mathf.Sin(radians));
        var down = new Vector2(-along.y, along.x);
        DrawLayoutLabel(LayoutItem.Title, HeadingBox(baseline - along * 16f, down, new Vector2(80f, 38f)),
            "Co-op", 32, TextAnchor.LowerCenter, angle: titleAngle);
        DrawLayoutLabel(LayoutItem.Version, HeadingBox(baseline + along * 37f, down, new Vector2(38f, 17f)),
            ModInfo.MOD_VERSION, 12, TextAnchor.LowerCenter, angle: titleAngle);
        DrawLayoutLabel(LayoutItem.Credit, new Rect(110f, 135f, 400f, 17f), "by; degvere", 13, TextAnchor.MiddleCenter,
            new Color32(185, 163, 132, 255));
    }

    private static Rect HeadingBox(Vector2 baselineCenter, Vector2 down, Vector2 size) =>
        new(baselineCenter - down * (size.y * 0.5f) - size * 0.5f, size);

    private void DisplayStart()
    {
        if (_firstShowing)
            _connection = Main.Multiplayer.LastConnectionInfo;

        string player = ReadTextField(LayoutItem.Name, "Player name", _connection.PlayerName, MultiplayerMenuArt.NameFrame, StandardValidator.PLAYER_LENGTH, ref _nameScrollStart);
        string password = ReadTextField(LayoutItem.Password, "Password", _connection.Password, MultiplayerMenuArt.PasswordFrame, 32, ref _passwordScrollStart);
        _connection = new ConnectionInfo("Steam", "steam-lobby", _sanitizer.CleanPlayer(player), _sanitizer.CleanPassword(password), 1);
        PlayerNameColors.UnlockForName(_connection.PlayerName);
        _firstShowing = false;

        DisplayPortraits();
        if (DrawButton(LayoutItem.Host, HostAction, "Host", 26))
            HostSession();
        if (DrawButton(LayoutItem.Join, RightAction, "Join", 26))
            JoinSession();
    }

    private void DisplayMiddle(bool waitingForInvite)
    {
        string message = waitingForInvite ? "Waiting for a Steam invitation..." : "Connecting to co-op...";
        DrawLayoutLabel(LayoutItem.Status, new Rect(112f, 186f, 396f, 58f), message, 21, TextAnchor.MiddleCenter);
        if (waitingForInvite && DrawButton(LayoutItem.Cancel, CancelInviteAction, "Cancel"))
        {
            CancelConnectionAttempt();
            Main.Multiplayer.SteamSessionManager.CancelInviteJoin();
        }
    }

    private void DisplayEnd(bool isHost)
    {
        string role = isHost ? "Hosting as" : "Connected as";
        DrawLayoutLabel(LayoutItem.Status, new Rect(112f, 320f, 396f, 34f), role + " " + _connection.PlayerName, 22, TextAnchor.MiddleCenter);
        DisplayPortraits();

        if (DrawButton(isHost ? LayoutItem.HostDisconnect : LayoutItem.GuestDisconnect, isHost ? LeftAction : CenterAction, "Disconnect"))
            TryDisconnect();
        if (isHost && DrawButton(LayoutItem.Invite, RightAction, "Invite"))
            Main.Multiplayer.SteamSessionManager.OpenInviteDialog();
    }

    private void DisplayPortraits()
    {
        if (MultiplayerMenuArt.PreviewEnabled && !_layout.Editing)
            return;

        const int columns = 4;
        const int slots = columns * 2;
        const float size = 68f;
        const float spacing = 82f;
        const float rowWidth = size + (columns - 1) * spacing;
        var grid = new Rect((PanelWidth - rowWidth) * 0.5f, 160f, rowWidth, 75f + size);
        if (Event.current.type == EventType.Repaint)
            _layout.RegisterAsset(LayoutItem.Portraits, grid, _layout.Depth(LayoutItem.Portraits, 4));
        byte selected = PlayerNameColors.Selected;

        for (byte index = 0; index < slots; index++)
        {
            var rect = new Rect(grid.x + index % columns * spacing, grid.y + index / columns * 75f, size, size);
            var item = (LayoutItem)((int)LayoutItem.PortraitOne + index);
            using var asset = new AssetScope(this, item, rect, 4, LayoutItem.Portraits, grid);
            bool supreme = index == Protocol.SupremeColorIndex;
            if (supreme && !PlayerNameColors.SupremeUnlocked)
            {
                var silhouette = PenitentHudIcon.GetPortrait(0);
                if (silhouette != null)
                    DrawArt(rect, silhouette, new Color32(0, 0, 0, 255));
                DrawPortraitLock(rect);
                continue;
            }

            bool taken = PlayerNameColors.IsTaken(index);
            bool enabled = GUI.enabled;
            GUI.enabled = enabled && !taken;
            string portraitLabel = PlayerNameColors.GetLabel(index);
            TrackHover(rect, portraitLabel);
            if (GUI.Button(rect, new GUIContent(string.Empty, portraitLabel), _button) && GUI.enabled)
            {
                PlayClickSound();
                PlayerNameColors.Select(index);
            }
            GUI.enabled = enabled;

            Color tint = taken ? new Color(0.48f, 0.48f, 0.48f, 0.55f)
                : selected == index ? Color.white : new Color(0.86f, 0.86f, 0.86f, 1f);
            var portrait = PenitentHudIcon.GetPortrait(index);
            bool glow = !taken && selected == index;
            if (supreme && Event.current.type == EventType.Repaint &&
                PenitentHudIcon.TryGetSupremeFrame(out var atlas, out var uv))
                DrawArt(rect, atlas, tint, glow, uv);
            else if (portrait != null)
                DrawArt(rect, portrait, tint, glow);

            if (!taken && selected == index)
                DrawArt(new Rect(rect.center.x - 10f, rect.yMax + 2f, 20f, 2f),
                    Texture2D.whiteTexture, new Color32(222, 204, 159, 255));
        }
    }

    private void DrawPortraitLock(Rect portrait)
    {
        if (Event.current.type != EventType.Repaint)
            return;

        if (_portraitLock == null && _slide >= 1f && Time.realtimeSinceStartup >= _nextLockSearch)
        {
            _nextLockSearch = Time.realtimeSinceStartup + 3f;
            foreach (var button in Resources.FindObjectsOfTypeAll<BossRushButton>())
            {
                var locked = NativeBossRushLock?.GetValue(button) as GameObject;
                var image = locked != null ? locked.GetComponentInChildren<Image>(true) : null;
                if (image != null && image.sprite != null)
                {
                    _portraitLock = image.sprite;
                    break;
                }
            }

            if (_portraitLock == null)
            {
                foreach (var sprite in Resources.FindObjectsOfTypeAll<Sprite>())
                {
                    string name = sprite.name;
                    if (string.Equals(name, "locked", System.StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(name, "icon_lock", System.StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(name, "padlock", System.StringComparison.OrdinalIgnoreCase))
                    {
                        _portraitLock = sprite;
                        break;
                    }
                }
            }
        }

        if (_portraitLock == null)
            return;

        Vector4 outer = UnityEngine.Sprites.DataUtility.GetOuterUV(_portraitLock);
        var uv = Rect.MinMaxRect(outer.x, outer.y, outer.z, outer.w);
        float half = 12f * _layout.Size(LayoutItem.Portraits);
        DrawUvArt(new Rect(portrait.center.x - half, portrait.center.y - half, 2f * half, 2f * half),
            _portraitLock.texture, Color.white, uv);
    }

    private void DrawLayoutLabel(LayoutItem item, Rect rect, string text, int size, TextAnchor alignment, Color? tint = null, float angle = 0f)
    {
        using var asset = BeginAsset(item, rect);
        DrawLabel(rect, text, size, alignment, tint, angle);
    }

    private Text MenuTextTemplate => _textTemplate != null ? _textTemplate : UnityReferences.TextObject?.GetComponent<Text>();

    private static int LabelFontSize(Font font, Text template, int size) =>
        font.dynamic || template == null ? size : Mathf.Max(1, template.fontSize);

    private void DrawLabel(Rect rect, string text, int size, TextAnchor alignment, Color? tint = null, float angle = 0f,
        bool shadow = true, Font fieldFont = null)
    {
        if (Event.current.type != EventType.Repaint)
            return;

        Color color = tint ?? new Color32(222, 204, 159, 255);
        Text template = MenuTextTemplate;
        Font font = fieldFont != null ? fieldFont : PlayerNameFont.ForText(template, text);
        EnsureCanvas();

        if (_labelCount == _nativeLabels.Count)
        {
            var item = new GameObject("Menu text", typeof(RectTransform), typeof(Text));
            item.transform.SetParent(_panelTransform, false);
            var textShadow = item.AddComponent<Shadow>();
            textShadow.effectColor = MultiplayerMenuArt.ShadowColor;
            _nativeLabels.Add(item.GetComponent<Text>());
        }

        Text label = _nativeLabels[_labelCount++];
        label.gameObject.SetActive(true);
        label.font = font;
        label.material = template != null && font == template.font ? template.material : null;
        label.raycastTarget = false;
        label.supportRichText = false;

        label.alignment = alignment;
        label.color = color;
        label.text = text;
        label.horizontalOverflow = HorizontalWrapMode.Overflow;
        label.verticalOverflow = VerticalWrapMode.Overflow;

        int fontSize = LabelFontSize(font, template, size);
        float scale = (float)size / fontSize;
        float shadowOffset = MultiplayerMenuArt.ShadowOffset / scale;
        Shadow effect = label.GetComponent<Shadow>();
        effect.enabled = shadow;
        effect.effectDistance = new Vector2(shadowOffset, -shadowOffset);
        label.fontSize = fontSize;
        PlaceGraphic(label.rectTransform, rect, scale, angle: angle, centered: angle != 0f);
    }

    private void DrawArt(Rect rect, Texture texture, Color color) =>
        DrawArt(rect, texture, color, false);

    private void DrawUvArt(Rect rect, Texture texture, Color color, Rect uv) =>
        DrawArt(rect, texture, color, false, uv);

    private void DrawRootArt(Rect rect, Texture texture, Rect uv) =>
        DrawArt(rect, texture, Color.white, false, uv, angle: 90f);

    private void DrawRoots(MultiplayerMenuRoots.RootLayer layer, float panelTop, int depth) =>
        _menuArt.DrawRoots(DrawArt, DrawRootArt, DrawAsset, _roots, layer, panelTop,
            MultiplayerMenuArt.TopInset + _layout.PanelPosition.y, depth);

    private void DrawAngledArt(Rect rect, Texture texture, Color color, float angle) =>
        DrawArt(rect, texture, color, false, angle: angle);

    private void DrawRootEditorLabel(Rect rect, string text, int size) =>
        DrawLabel(rect, text, size, TextAnchor.MiddleCenter);

    private void DrawEditorValue(Rect rect, TextEditor editor)
    {
        var textRect = new Rect(rect.x + 4f, rect.y, rect.width - 8f, rect.height);
        int scrollStart = 0;
        DrawFieldText(textRect, editor.text, 13, editor, ref scrollStart);
    }

    private void DrawArt(Rect rect, Texture texture, Color color, bool glow, Rect? uv = null, float angle = 0f)
    {
        if (Event.current.type != EventType.Repaint)
            return;
        EnsureCanvas();
        if (_artCount == _nativeArt.Count)
        {
            var item = new GameObject("Menu art", typeof(RectTransform), typeof(RawImage));
            item.transform.SetParent(_panelTransform, false);
            _nativeArt.Add(item.GetComponent<RawImage>());
        }
        RawImage art = _nativeArt[_artCount++];
        art.gameObject.SetActive(true);
        art.texture = texture;
        art.uvRect = uv ?? new Rect(0f, 0f, 1f, 1f);
        art.color = color;
        art.raycastTarget = false;

        var outline = art.GetComponent<Outline>();
        if (glow && outline == null)
        {
            outline = art.gameObject.AddComponent<Outline>();
            outline.effectColor = new Color32(242, 207, 132, 100);
            outline.effectDistance = new Vector2(1.3f, -1.3f);
        }
        if (outline != null)
            outline.enabled = glow;
        PlaceGraphic(art.rectTransform, rect, 1f, angle: angle, centered: angle != 0f);
    }

    private void EnsureCanvas()
    {
        if (_textCanvas == null)
        {
            var root = new GameObject("Multiplayer menu visuals", typeof(RectTransform), typeof(Canvas));
            root.transform.SetParent(transform, false);
            _textCanvas = root.GetComponent<Canvas>();
            _textCanvas.renderMode = RenderMode.ScreenSpaceOverlay;
            _textCanvas.sortingOrder = 32000;

            var panel = new GameObject("Sliding panel", typeof(RectTransform));
            _panelTransform = panel.GetComponent<RectTransform>();
            _panelTransform.SetParent(_textCanvas.transform, false);
            _panelTransform.anchorMin = _panelTransform.anchorMax = new Vector2(0f, 1f);
            _panelTransform.pivot = new Vector2(0f, 1f);
            _panelTransform.sizeDelta = new Vector2(PanelWidth, PanelHeight);
        }
        _textCanvas.enabled = true;
    }

    private AssetScope BeginAsset(LayoutItem item, Rect bounds, int depth = 4) => new(this, item, bounds, depth);

    private void DrawAsset(LayoutItem item, Rect bounds, int depth, System.Action draw)
    {
        using var asset = BeginAsset(item, bounds, depth);
        draw();
    }

    private AssetGroup GetAssetGroup(LayoutItem item, Rect bounds, int originalDepth, LayoutItem? parent,
        Rect parentBounds, Matrix4x4 parentMatrix)
    {
        int depth = _layout.Depth(item, parent.HasValue ? _layout.Depth(parent.Value, originalDepth) : originalDepth);
        _layout.RegisterAsset(item, bounds, depth, parentMatrix);
        if (_assetCount == _assetGroups.Count)
            _assetGroups.Add(new AssetGroup(_panelTransform));
        var group = _assetGroups[_assetCount++];
        group.Pivot = bounds.center;
        group.Depth = depth;
        group.ChildIndex = 0;
        if (parent.HasValue)
        {
            group.Inner ??= new AssetGroup(group.Transform);
            ConfigureAssetGroup(group, parent.Value, parentBounds.center);
            ConfigureAssetGroup(group.Inner, item, bounds.center - parentBounds.center);
            group.Content = group.Inner.Transform;
        }
        else
        {
            if (group.Inner != null)
                group.Inner.Transform.gameObject.SetActive(false);
            ConfigureAssetGroup(group, item, bounds.center);
            group.Content = group.Transform;
        }
        return group;
    }

    private void ConfigureAssetGroup(AssetGroup group, LayoutItem item, Vector2 localPivot)
    {
        Vector2 offset = localPivot + _layout.Offset(item);
        Vector2 scale = _layout.AssetScale(item);
        var effects = _layout.Effects(item);
        var position = new Vector2(offset.x, -offset.y);
        var stretch = new Vector3(scale.x, scale.y, 1f);
        Quaternion rotation = Quaternion.Euler(0f, 0f, effects.Angle);
        var target = group.Transform;
        if (!target.gameObject.activeSelf) target.gameObject.SetActive(true);
        if (target.anchoredPosition != position) target.anchoredPosition = position;
        if (target.localScale != stretch) target.localScale = stretch;
        if (target.localRotation != rotation) target.localRotation = rotation;
        if (group.Opacity.alpha != effects.Opacity) group.Opacity.alpha = effects.Opacity;
    }

    private void PlaceGraphic(RectTransform placement, Rect rect, float scale,
        float horizontalScale = 1f, float angle = 0f, bool centered = false)
    {
        RectTransform parent = _activeAsset?.Content ?? _panelTransform;
        if (placement.parent != parent)
            placement.SetParent(parent, false);
        var topLeft = new Vector2(0f, 1f);
        if (placement.anchorMin != topLeft || placement.anchorMax != topLeft)
            placement.anchorMin = placement.anchorMax = topLeft;
        var pivot = centered ? new Vector2(0.5f, 0.5f) : topLeft;
        if (placement.pivot != pivot)
            placement.pivot = pivot;
        Vector2 point = (centered ? rect.center : rect.position) - (_activeAsset?.Pivot ?? Vector2.zero);
        var position = new Vector2(point.x, -point.y);
        var size = rect.size / scale;
        var localScale = new Vector3(horizontalScale * scale, scale, 1f);
        var rotation = angle == 0f ? Quaternion.identity : Quaternion.Euler(0f, 0f, angle);
        if (placement.localRotation != rotation)
            placement.localRotation = rotation;
        if (placement.anchoredPosition != position)
            placement.anchoredPosition = position;
        if (placement.sizeDelta != size)
            placement.sizeDelta = size;
        if (placement.localScale != localScale)
            placement.localScale = localScale;
        int sibling = _activeAsset == null ? parent.childCount - 1 : _activeAsset.ChildIndex++;
        if (placement.GetSiblingIndex() != sibling)
            placement.SetSiblingIndex(sibling);
    }

    private bool DrawButton(LayoutItem item, Rect rect, string text, int size = 22)
    {
        using var asset = BeginAsset(item, rect);
        bool hover = TrackHover(rect, text);
        bool clicked = GUI.Button(rect, GUIContent.none, _button) && GUI.enabled;
        if (clicked)
            PlayClickSound();
        Color color = hover ? new Color32(255, 215, 26, 255) : new Color32(222, 204, 159, 255);
        DrawLabel(rect, text, size, TextAnchor.MiddleCenter, color);
        return clicked;
    }

    private void DrawCloseButton()
    {
        Rect rect = CloseAction;
        using var asset = BeginAsset(LayoutItem.Close, rect);
        bool highlighted = TrackHover(rect, "Close");
        _menuArt.DrawCloseIcon(DrawAngledArt, rect, highlighted);
        if (GUI.Button(rect, new GUIContent(string.Empty, "Close"), _button) && GUI.enabled)
        {
            PlayClickSound();
            SetOpenStatus(false);
        }
    }

    private string ReadTextField(LayoutItem item, string label, string value, Rect frame, int maxLength, ref int scrollStart)
    {
        Rect group = MultiplayerMenuArt.FieldGroup(frame);
        using var asset = BeginAsset(item, group);
        _menuArt.DrawField(DrawArt, frame);
        var caption = new Rect(group.x, frame.y, frame.x - group.x - 6f, frame.height);
        DrawLabel(caption, label, 20, TextAnchor.MiddleRight);
        Rect input = MultiplayerMenuArt.FieldInput(frame);
        DrawArt(input, Texture2D.whiteTexture, FieldFill);
        Rect textInput = input;
        bool password = item == LayoutItem.Password;
        string controlName = password ? PasswordControlName : NameControlName;
        bool refocusPassword = false;
        int previousCursor = value.Length;
        int previousAnchor = value.Length;
        if (password)
        {
            float buttonWidth = Mathf.Min(48f, input.width * 0.26f);
            var button = new Rect(input.xMax - buttonWidth, input.y + 1f, buttonWidth, input.height - 2f);
            textInput.xMax = button.xMin;
            refocusPassword = DrawPasswordToggle(button);
            if (refocusPassword)
            {
                var previousEditor = FocusedField(controlName);
                if (previousEditor != null)
                {
                    previousCursor = previousEditor.cursorIndex;
                    previousAnchor = previousEditor.selectIndex;
                }
                _passwordHidden = !_passwordHidden;
            }
        }
        bool masked = password && _passwordHidden;
        const int size = 18;
        Event inputEvent = Event.current;
        bool editable = _slide >= 1f && GUI.enabled;
        bool hovered = editable && TrackHover(textInput, label);
        var textRect = new Rect(textInput.x + FieldPadding, textInput.y,
            Mathf.Max(1f, textInput.width - 2f * FieldPadding), textInput.height);
        if (inputEvent.type == EventType.Repaint)
        {
            TextEditor focusedEditor = null;
            if (editable)
            {
                // Reserve the same control ID the built-in field uses on input passes.
                // The canvas owns all rendering, including the caret and selection.
                GUI.SetNextControlName(controlName);
                int id = masked && TouchScreenKeyboard.isSupported
                    ? GUIUtility.GetControlID(FocusType.Keyboard)
                    : GUIUtility.GetControlID(FocusType.Keyboard, textInput);
                if (GUIUtility.keyboardControl == id)
                    focusedEditor = GUIUtility.QueryStateObject(typeof(TextEditor), id) as TextEditor;
            }
            string displayed = masked ? new string('*', value.Length) : value;
            DrawFieldText(textRect, displayed, size, focusedEditor, ref scrollStart);
            return value;
        }

        if (!editable)
            return value;

        bool clicked = hovered && inputEvent.type == EventType.MouseDown && inputEvent.button == 0;
        bool dragged = inputEvent.type == EventType.MouseDrag && GUIUtility.hotControl != 0 &&
            GUIUtility.hotControl == GUIUtility.keyboardControl && GUI.GetNameOfFocusedControl() == controlName;
        bool extendSelection = inputEvent.shift;
        float pointerX = inputEvent.mousePosition.x;
        if (clicked)
            PlayClickSound();

        _field.fontSize = size;
        GUI.SetNextControlName(controlName);
        value = masked
            ? GUI.PasswordField(textInput, value, '*', maxLength, _field)
            : GUI.TextField(textInput, value, maxLength, _field);
        if (refocusPassword)
            GUI.FocusControl(controlName);
        TextEditor editor = FocusedField(controlName);
        if (editor != null && refocusPassword)
        {
            editor.cursorIndex = Mathf.Clamp(previousCursor, 0, value.Length);
            editor.selectIndex = Mathf.Clamp(previousAnchor, 0, value.Length);
        }
        if (editor != null && (dragged || (clicked && inputEvent.clickCount == 1)))
        {
            string displayed = masked ? new string('*', value.Length) : value;
            int start = Mathf.Clamp(scrollStart, 0, displayed.Length);
            string visible = displayed.Substring(start);
            var glyphs = MeasureFieldGlyphs(visible, FieldFont(displayed), size, out float scale);
            float origin = GlyphPosition(glyphs, 0);
            int index = 0;
            float distance = pointerX - textRect.x;
            while (index < visible.Length)
            {
                float center = (GlyphPosition(glyphs, index) + GlyphPosition(glyphs, index + 1)) * 0.5f;
                if (distance < (center - origin) * scale)
                    break;
                index++;
            }
            editor.cursorIndex = start + index;
            if (!dragged && !extendSelection)
                editor.selectIndex = start + index;
        }
        return value;
    }

    private static TextEditor FocusedField(string name) => GUI.GetNameOfFocusedControl() == name
        ? GUIUtility.QueryStateObject(typeof(TextEditor), GUIUtility.keyboardControl) as TextEditor
        : null;

    private Font FieldFont(string text)
    {
        Font font = MenuTextTemplate?.font;
        if (font == null)
            return PlayerNameFont.Fallback;
        foreach (char character in text)
            if (!char.IsWhiteSpace(character) && !font.HasCharacter(character))
                return PlayerNameFont.Fallback;
        return font;
    }

    private IList<UICharInfo> MeasureFieldGlyphs(string text, Font font, int size, out float scale)
    {
        int fontSize = LabelFontSize(font, MenuTextTemplate, size);
        float pixelsPerUnit = 1f;
        if (font.dynamic && _textCanvas != null)
            pixelsPerUnit = _textCanvas.scaleFactor;
        else if (!font.dynamic && font.fontSize > 0)
            pixelsPerUnit = (float)font.fontSize / fontSize;

        // Use the Canvas text generator's glyph positions, including bitmap-font spacing.
        var settings = new TextGenerationSettings
        {
            font = font,
            fontSize = font.dynamic ? fontSize : 0,
            color = Color.white,
            lineSpacing = 1f,
            scaleFactor = pixelsPerUnit,
            textAnchor = TextAnchor.MiddleLeft,
            horizontalOverflow = HorizontalWrapMode.Overflow,
            verticalOverflow = VerticalWrapMode.Overflow,
            pivot = new Vector2(0f, 1f)
        };
        _fieldMeasure.Populate(text, settings);
        scale = (float)size / fontSize / pixelsPerUnit;
        return _fieldMeasure.characters;
    }

    private static float GlyphPosition(IList<UICharInfo> glyphs, int index)
    {
        if (glyphs.Count == 0)
            return 0f;
        if (index < glyphs.Count)
            return glyphs[index].cursorPos.x;
        UICharInfo last = glyphs[glyphs.Count - 1];
        return last.cursorPos.x + last.charWidth;
    }

    private void DrawFieldText(Rect rect, string text, int size, TextEditor editor, ref int scrollStart)
    {
        Font font = FieldFont(text);
        var glyphs = MeasureFieldGlyphs(text, font, size, out float scale);
        float Width(int from, int to) => (GlyphPosition(glyphs, to) - GlyphPosition(glyphs, from)) * scale;
        int cursor = editor == null ? 0 : Mathf.Clamp(editor.cursorIndex, 0, text.Length);
        int anchor = editor == null ? 0 : Mathf.Clamp(editor.selectIndex, 0, text.Length);
        int start = Mathf.Clamp(scrollStart, 0, cursor);
        while (start < cursor && Width(start, cursor) > rect.width)
            start++;
        while (start > 0 && Width(start - 1, cursor) <= rect.width)
            start--;
        int end = text.Length;
        while (end > start && Width(start, end) > rect.width)
            end--;
        scrollStart = start;

        string visible = text.Substring(start, end - start);
        if (start != 0 || end != text.Length)
            glyphs = MeasureFieldGlyphs(visible, font, size, out scale);
        float CursorX(int index) =>
            Mathf.Clamp(rect.x + Width(0, Mathf.Clamp(index, start, end) - start), rect.x, rect.xMax);
        float lineHeight = Mathf.Min(rect.height - 2f, size + 2f);
        float top = rect.center.y - lineHeight * 0.5f;
        if (editor != null && cursor != anchor)
        {
            float left = CursorX(Mathf.Min(cursor, anchor));
            float right = CursorX(Mathf.Max(cursor, anchor));
            DrawArt(new Rect(left, top, right - left, lineHeight), Texture2D.whiteTexture, new Color32(158, 111, 43, 150));
        }
        DrawLabel(rect, visible, size, TextAnchor.MiddleLeft, FieldText, shadow: false, fieldFont: font);
        if (editor != null && cursor == anchor && Time.unscaledTime % 1f < 0.6f)
            DrawArt(new Rect(Mathf.Min(CursorX(cursor), rect.xMax - 1f), top, 1f, lineHeight), Texture2D.whiteTexture, FieldText);
    }

    private bool DrawPasswordToggle(Rect rect)
    {
        bool hover = TrackHover(rect, "Password visibility");
        bool clicked = _slide >= 1f && GUI.enabled && GUI.Button(rect, GUIContent.none, _button);
        if (clicked)
            PlayClickSound();
        DrawLabel(rect, _passwordHidden ? "Show" : "Hide", 12,
            TextAnchor.MiddleCenter, hover ? new Color32(255, 215, 26, 255) : FieldText);
        return clicked;
    }

    private bool TrackHover(Rect rect, string control)
    {
        if (!GUI.enabled || !_activeItem.HasValue || !rect.Contains(Event.current.mousePosition))
            return false;

        _nextHoveredControl = control;
        _nextHoveredItem = _activeItem.Value;
        return true;
    }

    private void PlayClickSound()
    {
        if (_activeItem.HasValue)
            PlayMenuSound(_layout.Sound(_activeItem.Value, 1));
    }

    private readonly HashSet<string> _reportedInvalidSounds = new();

    private FMOD.Studio.EventInstance CreateMenuSound(MultiplayerMenuAssetSettings.Sound sound, Vector3 position)
    {
        string path = sound.Event;
        var audio = Core.Audio;
        if (audio == null || string.IsNullOrEmpty(path) || sound.Volume <= 0f)
            return default;
        try
        {
            var instance = audio.CreateEvent(path, position);
            if (instance.isValid())
            {
                instance.setVolume(sound.Volume);
                instance.setPitch(sound.Pitch);
                return instance;
            }
        }
        catch (FMODUnity.EventNotFoundException)
        {
        }
        if (_reportedInvalidSounds.Add(path))
            ModLog.Warn("Som do menu indisponível: " + path);
        return default;
    }

    private void PlayMenuSound(MultiplayerMenuAssetSettings.Sound sound, string hover = null, LayoutItem item = default)
    {
        if (string.IsNullOrEmpty(sound.Event) || sound.Volume <= 0f)
            return;
        if (sound.Delay > 0f)
            _pendingSounds.Add(new PendingSound(sound, Time.unscaledTime + sound.Delay, hover, item));
        else
            PlayMenuSoundNow(sound);
    }

    private void UpdateMenuSounds()
    {
        for (int i = 0; i < _pendingSounds.Count;)
        {
            PendingSound pending = _pendingSounds[i];
            if (pending.Hover != null && (!_open || pending.Hover != _hoveredControl || pending.Item != _hoveredItem))
                _pendingSounds.RemoveAt(i);
            else if (pending.DueAt <= Time.unscaledTime)
            {
                _pendingSounds.RemoveAt(i);
                PlayMenuSoundNow(pending.Sound);
            }
            else
                i++;
        }
        StopLimitedSounds(false);
    }

    private void StopLimitedSounds(bool stopAll)
    {
        for (int i = _limitedSounds.Count - 1; i >= 0; i--)
        {
            var sample = _limitedSounds[i];
            if (!stopAll && sample.StopAt > Time.unscaledTime)
                continue;
            var instance = sample.Instance;
            if (instance.isValid())
            {
                instance.stop(stopAll ? FMOD.Studio.STOP_MODE.IMMEDIATE : FMOD.Studio.STOP_MODE.ALLOWFADEOUT);
                instance.release();
            }
            _limitedSounds.RemoveAt(i);
        }
    }

    private void PlayMenuSoundNow(MultiplayerMenuAssetSettings.Sound sound)
    {
        var instance = CreateMenuSound(sound, Vector3.zero);
        if (!instance.isValid())
            return;
        instance.start();
        if (instance.getDescription(out var description) == FMOD.RESULT.OK &&
            description.isOneshot(out bool oneShot) == FMOD.RESULT.OK && oneShot)
            instance.release();
        else
            _limitedSounds.Add(new LimitedSound(instance, Time.unscaledTime + 2f));
    }

    private bool ValidatePlayerDetails()
    {
        bool valid = true;
        if (!_validator.IsPlayerValid(_connection.PlayerName))
        {
            Main.Multiplayer.NotificationManager.DisplayNotification("Input error: Player name is invalid");
            valid = false;
        }

        if (!_validator.IsPasswordValid(_connection.Password))
        {
            Main.Multiplayer.NotificationManager.DisplayNotification("Input error: Password is invalid");
            valid = false;
        }

        if (!_validator.IsTeamValid(_connection.TeamNumber))
        {
            Main.Multiplayer.NotificationManager.DisplayNotification("Input error: Team number is invalid");
            valid = false;
        }

        return valid;
    }

    private void HostSession()
    {
        if (!ValidatePlayerDetails()) return;
        _passwordHidden = true;
        _attemptingConnection = true;
        _waitingForInvite = false;
        Main.Multiplayer.NetworkManager.OnConnect += OnConnect;
        Main.Multiplayer.SteamSessionManager.Host(_connection.PlayerName, _connection.Password, _connection.TeamNumber);
    }

    private void JoinSession()
    {
        if (!ValidatePlayerDetails()) return;
        _passwordHidden = true;
        _attemptingConnection = true;
        _waitingForInvite = true;
        Main.Multiplayer.NetworkManager.OnConnect += OnConnect;
        Main.Multiplayer.SteamSessionManager.PrepareJoinByInvite(
            _connection.PlayerName, _connection.Password, _connection.TeamNumber);
    }

    internal void CancelConnectionAttempt()
    {
        _attemptingConnection = false;
        _waitingForInvite = false;
        Main.Multiplayer.NetworkManager.OnConnect -= OnConnect;
    }

    private void OnConnect(bool success, RefusalType refusal)
    {
        _attemptingConnection = false;
        _waitingForInvite = false;

        if (!success && Main.Multiplayer.SteamSessionManager.IsInLobby)
            Main.Multiplayer.SteamSessionManager.LeaveSession();

        Main.Multiplayer.LastConnectionInfo = _connection;
        Main.Multiplayer.NetworkManager.OnConnect -= OnConnect;
    }

    private void TryDisconnect()
    {
        ModLog.Info($"Disconnecting from {_connection.ServerIp}");
        Main.Multiplayer.NetworkManager.Disconnect();
    }
}
