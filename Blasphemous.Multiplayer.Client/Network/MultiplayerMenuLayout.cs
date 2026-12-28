using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using BepInEx.Configuration;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.Network;

internal sealed class MultiplayerMenuLayout
{
    internal enum Item
    {
        GameLogo, Title, Version, Credit, Portraits, Name, Password, Cherub, Host, Join, Status, Cancel,
        HostDisconnect, GuestDisconnect, Invite, Background, TopBorder, BottomBorder, LeftBorder, RightBorder, Emblem,
        LeftRoot, RightRoot, Close, BirdOne, BirdTwo, BirdThree,
        PortraitOne, PortraitTwo, PortraitThree, PortraitFour, PortraitFive, PortraitSix, PortraitSeven, PortraitEight
    }

    internal enum Screen { Entry, Waiting, Host, Guest }
    private enum Inspector { Visual, Sound, Motion, Position }
    // Keep the saved enum values. The editor numbers follow the drawing order below.
    internal enum BorderLayer { BehindContent, AboveContent, InFront, BehindBackground, AboveControls, BehindBirds, AboveBirds }

    private static readonly BorderLayer[] TopLayerOrder =
    {
        BorderLayer.BehindBackground, BorderLayer.BehindContent, BorderLayer.AboveControls, BorderLayer.AboveContent,
        BorderLayer.BehindBirds, BorderLayer.AboveBirds, BorderLayer.InFront
    };
    private static readonly string[] TopLayerDescriptions =
    {
        "Atrás do fundo", "Entre o fundo e os controles", "Sobre os controles, atrás das bordas laterais",
        "Sobre as bordas, atrás das raízes da moldura", "Sobre a moldura, atrás dos pássaros",
        "Sobre os pássaros, atrás das raízes da frente", "À frente dos pássaros e das raízes"
    };
    private static readonly Item[] Items = (Item[])Enum.GetValues(typeof(Item));
    private static readonly string[] Screens = { "Entrada", "Espera", "Host", "Convidado" };
    private static readonly string[] Labels =
    {
        "Logo Blasphemous", "Título Co-op", "Versão", "Crédito", "Retratos", "Nick", "Senha", "Querubim",
        "Host", "Join (entrada)", "Mensagem", "Cancelar espera", "Sair (host)", "Sair (convidado)",
        "Invite (sessão)", "Fundo", "Borda superior", "Borda inferior", "Borda esquerda", "Borda direita", "Emblema",
        "Raiz esquerda", "Raiz direita", "Botão X", "Pássaro 1", "Pássaro 2", "Pássaro 3",
        "Retrato 1", "Retrato 2", "Retrato 3", "Retrato 4", "Retrato 5", "Retrato 6", "Retrato 7", "Retrato 8"
    };

    private sealed class Placement
    {
        internal readonly ConfigEntry<string> Config;
        internal Vector2 Offset;
        internal float Scale = 1f;

        internal Placement(Item item, ConfigEntry<string> config)
        {
            Config = config;
            Load(item, config.Value);
        }

        private void Load(Item item, string value)
        {
            Offset = Vector2.zero;
            Scale = 1f;
            string[] parts = value.Split(',');
            if (parts.Length == 3 &&
                float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float x) &&
                float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float y) &&
                float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float scale) &&
                !float.IsNaN(x) && !float.IsNaN(y) && !float.IsNaN(scale))
            {
                Offset = ClampOffset(item, new Vector2(x, y));
                Scale = Mathf.Clamp(scale, 0.5f, 1.5f);
            }
        }

        internal void Save() => Config.Value = string.Format(CultureInfo.InvariantCulture,
            "{0:0.##},{1:0.##},{2:0.##}", Offset.x, Offset.y, Scale);

        internal void Reset(Item item)
        {
            Load(item, (string)Config.DefaultValue);
            Save();
        }
    }

    private readonly struct EditorProperty
    {
        internal readonly string Label;
        internal readonly float Value, Min, Max;
        internal bool IsPercentage => Label == "Opacidade" || Label == "Volume" || Label == "Transparência";
        internal string Unit => IsPercentage ? "%" : Label == "Rotação" ? "°" : string.Empty;
        internal string DisplayNumber => (IsPercentage ? Value * 100f : Value).ToString("0.##", CultureInfo.CurrentCulture);

        internal EditorProperty(string label, float value, float min, float max)
        {
            Label = label;
            Value = value;
            Min = min;
            Max = max;
        }
    }

    private readonly Placement[] _placements = new Placement[Labels.Length];
    private readonly MultiplayerMenuAssetSettings[] _effects = new MultiplayerMenuAssetSettings[Labels.Length];
    private readonly MultiplayerMenuAssetSettings.Sound[][] _sounds = new MultiplayerMenuAssetSettings.Sound[Labels.Length][];
    private readonly Rect[] _bounds = new Rect[Labels.Length];
    private readonly Rect[] _hitBounds = new Rect[Labels.Length];
    private readonly Matrix4x4[] _hitSpace = new Matrix4x4[Labels.Length];
    private readonly Matrix4x4[] _dragSpace = new Matrix4x4[Labels.Length];
    private readonly int[] _assetOrder = new int[Labels.Length];
    private readonly List<Item> _visible = new();
    private readonly MultiplayerMenuRoots _roots;
    private readonly MultiplayerMenuRoots.Setting[] _panelPosition;
    private Item _selection;
    private Item _panelSelection;
    private Item _rootSelection = Item.LeftRoot;
    private bool _editingRoots;
    private Inspector _inspector;
    private int _soundIndex;
    private int _itemPage;
    private int _assetSerial;
    private Item? _draggedItem;
    private Item? _mouseDragSelection;
    private int _draggedProperty = -1;
    private float _positionSliderStartX;
    private int _editedProperty = -1;
    private TextEditor _valueEditor;
    private bool _invalidValue;
    private Vector2 _grabOffset;
    private float _copiedUntil;
    private static readonly Rect Editor = new(34f, 554f, 552f, 244f);
    private static readonly Rect PanelTab = new(44f, 562f, 84f, 25f);
    private static readonly Rect RootsTab = new(132f, 562f, 84f, 25f);
    private static readonly Rect PositionTab = new(220f, 562f, 89f, 25f);
    private static readonly Rect ResetButton = new(313f, 562f, 81f, 25f);
    private static readonly Rect CopyButton = new(398f, 562f, 93f, 25f);
    private static readonly Rect ExitButton = new(495f, 562f, 81f, 25f);
    private static readonly Rect VisualTab = new(291f, 595f, 82f, 21f);
    private static readonly Rect AudioTab = new(377f, 595f, 82f, 21f);
    private static readonly Rect MotionTab = new(463f, 595f, 113f, 21f);
    private static readonly Rect OriginalLayerButton = new(291f, 761f, 57f, 23f);
    private static readonly Rect SoundNameBox = new(291f, 644f, 285f, 19f);
    private static readonly Rect TestSoundButton = new(466f, 619f, 110f, 21f);
    private static readonly Rect PreviousPage = new(44f, 782f, 55f, 14f);
    private static readonly Rect NextPage = new(222f, 782f, 56f, 14f);
    private const int ItemsPerPage = 20;
    private const int SoundNameProperty = 8;

    internal bool Editing { get; private set; }
    internal bool ExitRequested { get; private set; }
    internal Screen Preview { get; private set; }
    internal Action<MultiplayerMenuAssetSettings.Sound> TestSound;
    internal MultiplayerMenuAssetSettings.Sound RootSound => _sounds[(int)Item.LeftRoot][0];
    internal Vector2 PanelPosition => new(_panelPosition[0].Value, _panelPosition[1].Value);

    internal MultiplayerMenuLayout(ConfigFile config, MultiplayerMenuRoots roots)
    {
        _roots = roots;
        _panelPosition = new[]
        {
            new MultiplayerMenuRoots.Setting(config, "X", "Posição X", 0f, -220f, 220f, "MenuPosition"),
            new MultiplayerMenuRoots.Setting(config, "Y", "Posição Y", -8f, -32f, 48f, "MenuPosition")
        };
        const string effects = "MenuLayoutEffects";
        float oldBackground = config.Bind(effects, "BackgroundTransparency", 0.02f).Value;
        float oldWidth = config.Bind(effects, "TopBorderWidth", 1f).Value;
        float oldHeight = config.Bind(effects, "TopBorderHeight", 1f).Value;
        float oldAngle = config.Bind(effects, "TopBorderAngle", 0f).Value;
        float oldOpacity = config.Bind(effects, "TopBorderOpacity", 1f).Value;
        int oldLayer = Array.IndexOf(TopLayerOrder, config.Bind(effects, "TopBorderLayer", BorderLayer.BehindContent).Value);

        foreach (Item item in Items)
        {
            int index = (int)item;
            bool top = item == Item.TopBorder;
            bool background = item == Item.Background;
            string key = item.ToString();
            _placements[index] = new Placement(item, config.Bind("MenuLayout", key, DefaultPlacement(item)));
            bool root = IsRoot(item);
            var defaultStretch = root ? new Vector2(1f, 1.3f) : Vector2.one;
            float defaultAngle = item == Item.LeftRoot ? 1f : item == Item.RightRoot ? -1f : 0f;
            float defaultOpacity = background ? 0.98f : 1f;
            int defaultLayer = top ? 0 : MultiplayerMenuAssetSettings.OriginalLayer;
            _effects[index] = new MultiplayerMenuAssetSettings(config, key, defaultOpacity, defaultLayer,
                top ? new Vector2(ClampLegacy(oldWidth, 1f, 0.5f, 2f), ClampLegacy(oldHeight, 1f, 0.5f, 2f)) : defaultStretch,
                top ? ClampLegacy(oldAngle, 0f, -180f, 180f) : defaultAngle,
                top ? ClampLegacy(oldOpacity, 1f, 0f, 1f) :
                    background && !Mathf.Approximately(oldBackground, 0.10f)
                        ? 1f - ClampLegacy(oldBackground, 0.02f, 0f, 1f) : defaultOpacity,
                top && oldLayer > 1 ? oldLayer : defaultLayer, defaultStretch, defaultAngle);
            if (HasButtonSound(item))
                _sounds[index] = new MultiplayerMenuAssetSettings.Sound[] { new(config, key + "Hover"), new(config, key + "Click") };
        }
        _sounds[(int)Item.LeftRoot] = _sounds[(int)Item.RightRoot] = new MultiplayerMenuAssetSettings.Sound[]
        {
            new(config, "RootMotion", -roots.SoundLead, "event:/SFX/Level/Roots", rootMotion: true)
        };
    }

    private static float ClampLegacy(float value, float fallback, float min, float max) =>
        float.IsNaN(value) ? fallback : Mathf.Clamp(value, min, max);

    private static bool HasButtonSound(Item item) => item is Item.Name or Item.Password or Item.Host
        or Item.Join or Item.Cancel or Item.HostDisconnect or Item.GuestDisconnect or Item.Invite or Item.Close ||
        (int)item >= (int)Item.PortraitOne && (int)item <= (int)Item.PortraitEight;

    internal MultiplayerMenuAssetSettings.Sound Sound(Item item, int index) => _sounds[(int)item][index];

    internal void SetButtonSounds(string hover, string click)
    {
        foreach (Item item in Items)
        {
            if (!HasButtonSound(item))
                continue;
            Sound(item, 0).NativeEvent = hover;
            Sound(item, 1).NativeEvent = click;
        }
    }

    private static string DefaultPlacement(Item item) => item switch
    {
        Item.GameLogo => "1.2,5.4,1.17",
        Item.Title => "51,8.4,1.5",
        Item.Version => "62.4,18.6,1.1",
        Item.Credit => "-173.4,364.8,0.88",
        Item.Portraits => "3.6,-5.1,1.16",
        Item.Name => "40.3,1.8,1",
        Item.Password => "42.3,-1.2,1",
        Item.Cherub => "0,-3.6,1.32",
        Item.Host => "-24.6,-2.4,1",
        Item.Join => "18.6,-2.4,1",
        Item.Status => "3,-1.2,1.48",
        Item.Cancel => "-158.4,-106.8,1.12",
        Item.HostDisconnect => "-34.8,-6.6,1",
        Item.GuestDisconnect => "0,-61.8,1",
        Item.Invite => "20.4,-6,1",
        Item.TopBorder => "-1,5.4,1.1",
        Item.Emblem => "0.4,-9.6,1.3",
        Item.Close => "-9,2,1.15",
        _ => "0,0,1"
    };

    internal void SetEditing(bool editing, Screen current = Screen.Entry, bool? selectRoots = null)
    {
        FinishValueEdit();
        FinishDrag();
        ExitRequested = false;
        if (editing && !Editing)
        {
            _mouseDragSelection = null;
            Preview = current;
            _visible.Clear();
            _itemPage = 0;
        }
        Editing = editing;
        if (editing && selectRoots.HasValue)
            SelectTab(selectRoots.Value);
    }

    internal void FinishDrag()
    {
        if (_draggedItem.HasValue)
            SavePosition(_draggedItem.Value);
        _draggedItem = null;
        if (_draggedProperty >= 0)
        {
            var property = Property(_draggedProperty);
            SetProperty(_draggedProperty, property.Value, save: true);
        }
        _draggedProperty = -1;
    }

    internal void BeginDraw()
    {
        _visible.Clear();
        _assetSerial = 0;
    }

    private void SelectTab(bool roots)
    {
        FinishDrag();
        _mouseDragSelection = null;
        if (_inspector == Inspector.Position)
            _inspector = Inspector.Visual;
        _editingRoots = roots;
        _selection = roots ? _rootSelection : _panelSelection;
        _soundIndex = 0;
        ShowSelectedPage();
        ValidateInspector();
    }

    private void Select(Item item)
    {
        _mouseDragSelection = null;
        _selection = item;
        _editingRoots = IsRoot(item);
        if (_editingRoots)
            _rootSelection = item;
        else
            _panelSelection = item;
        _soundIndex = 0;
        ShowSelectedPage();
        ValidateInspector();
    }

    private int ItemPageCount
    {
        get
        {
            int count = 0;
            foreach (Item item in _visible)
                if (IsRoot(item) == _editingRoots) count++;
            return Mathf.Max(1, (count + ItemsPerPage - 1) / ItemsPerPage);
        }
    }

    private void ShowSelectedPage()
    {
        int index = 0;
        foreach (Item item in Items)
        {
            if (IsRoot(item) != _editingRoots || !_visible.Contains(item)) continue;
            if (item == _selection)
            {
                _itemPage = index / ItemsPerPage;
                return;
            }
            index++;
        }
        _itemPage = 0;
    }

    private void ValidateInspector()
    {
        if ((_inspector == Inspector.Sound && _sounds[(int)_selection] == null) ||
            (_inspector == Inspector.Motion && !_editingRoots))
            _inspector = Inspector.Visual;
    }

    private static bool IsRoot(Item item) => item == Item.LeftRoot || item == Item.RightRoot;

    private void Register(Item item, Rect bounds)
    {
        if (_visible.Contains(item))
            return;
        _visible.Add(item);
        _bounds[(int)item] = bounds;
    }

    internal float Size(Item item) => _placements[(int)item].Scale;

    internal MultiplayerMenuAssetSettings Effects(Item item) => _effects[(int)item];
    internal Vector2 Offset(Item item) => IsRoot(item) ? Vector2.zero : _placements[(int)item].Offset;
    internal Vector2 AssetScale(Item item) => Effects(item).Stretch * Size(item);
    internal int Depth(Item item, int originalDepth) =>
        Effects(item).Layer < 0 ? originalDepth : Effects(item).Layer * 2 + 1;

    internal Matrix4x4 AssetMatrix(Item item, Vector2 pivot)
    {
        Vector2 anchor = pivot + Offset(item);
        Vector2 scale = AssetScale(item);
        return Matrix4x4.TRS(new Vector3(anchor.x, anchor.y, 0f), Quaternion.Euler(0f, 0f, -Effects(item).Angle),
            new Vector3(scale.x, scale.y, 1f)) * Matrix4x4.Translate(new Vector3(-pivot.x, -pivot.y, 0f));
    }

    internal Vector2 PlacePoint(Item item, Vector2 point, Rect reference) =>
        AssetMatrix(item, reference.center).MultiplyPoint3x4(point);

    internal void RegisterAsset(Item item, Rect bounds, int depth, Matrix4x4? parent = null)
    {
        if (!Editing) return;
        _assetOrder[(int)item] = depth * Labels.Length * 2 + _assetSerial++;
        if (_visible.Contains(item)) return;
        Matrix4x4 baseMatrix = parent ?? Matrix4x4.identity;
        Matrix4x4 matrix = baseMatrix * AssetMatrix(item, bounds.center);
        Vector2 a = matrix.MultiplyPoint3x4(new Vector2(bounds.xMin, bounds.yMin));
        Vector2 b = matrix.MultiplyPoint3x4(new Vector2(bounds.xMax, bounds.yMin));
        Vector2 c = matrix.MultiplyPoint3x4(new Vector2(bounds.xMin, bounds.yMax));
        Vector2 d = matrix.MultiplyPoint3x4(new Vector2(bounds.xMax, bounds.yMax));
        Vector2 min = Vector2.Min(Vector2.Min(a, b), Vector2.Min(c, d));
        Vector2 max = Vector2.Max(Vector2.Max(a, b), Vector2.Max(c, d));
        _hitBounds[(int)item] = bounds;
        _hitSpace[(int)item] = matrix.inverse;
        _dragSpace[(int)item] = baseMatrix.inverse;
        Register(item, Rect.MinMaxRect(min.x, min.y, max.x, max.y));
    }

    internal void HandleInput(Event e, Vector2 mouse)
    {
        if (_visible.Count == 0)
            return;

        EnsureSelection();
        if (HandleValueInput(e, mouse))
            return;

        Vector2 step = Vector2.zero;
        if (e.type == EventType.KeyDown)
        {
            switch (e.keyCode)
            {
                case KeyCode.Tab:
                    FinishDrag();
                    SelectRelative(e.shift ? -1 : 1);
                    break;
                case KeyCode.R:
                    FinishDrag();
                    ResetSelection();
                    break;
                case KeyCode.C:
                    CopyLayout();
                    break;
                case KeyCode.L when _inspector == Inspector.Visual:
                    CycleLayer();
                    break;
                case KeyCode.LeftArrow: step = Vector2.left; break;
                case KeyCode.RightArrow: step = Vector2.right; break;
                case KeyCode.UpArrow: step = Vector2.down; break;
                case KeyCode.DownArrow: step = Vector2.up; break;
                default: return;
            }
            if (step != Vector2.zero)
            {
                step *= e.shift ? 5f : 1f;
                if (_inspector == Inspector.Position)
                {
                    int axis = step.x == 0f ? 1 : 0;
                    SetProperty(axis, PanelPosition[axis] + step[axis], save: true);
                }
                else
                {
                    Move(_selection, Position(_selection) + step);
                    SavePosition(_selection);
                }
            }
        }
        else if (e.type == EventType.MouseDown && e.button == 0)
        {
            FinishDrag();
            if (Editor.Contains(mouse))
                HandleEditorClick(mouse);
            else if (_inspector != Inspector.Position)
            {
                int highest = -1;
                Item? picked = null;
                for (int i = _visible.Count - 1; i >= 0; i--)
                {
                    Item item = _visible[i];
                    int index = (int)item;
                    int order = _assetOrder[index];
                    if (order <= highest || Effects(item).Opacity <= 0f ||
                        !_hitBounds[index].Contains(_hitSpace[index].MultiplyPoint3x4(mouse)))
                        continue;
                    highest = order;
                    picked = item;
                }
                if (picked.HasValue)
                {
                    Item item = picked.Value;
                    bool canDrag = _mouseDragSelection == item && _selection == item;
                    Select(item);
                    _mouseDragSelection = item;
                    if (canDrag)
                    {
                        _draggedItem = item;
                        _grabOffset = (Vector2)_dragSpace[(int)item].MultiplyPoint3x4(mouse) - Position(item);
                    }
                }
                else
                    _mouseDragSelection = null;
            }
        }
        else if (e.type == EventType.MouseDrag && e.button == 0 && _draggedProperty >= 0)
        {
            SlideProperty(mouse.x + (_inspector == Inspector.Position ? PanelPosition.x - _positionSliderStartX : 0f));
        }
        else if (e.type == EventType.MouseDrag && e.button == 0 && _draggedItem.HasValue)
        {
            Item item = _draggedItem.Value;
            Move(item, (Vector2)_dragSpace[(int)item].MultiplyPoint3x4(mouse) - _grabOffset);
        }
        else if (e.type == EventType.MouseUp && e.button == 0 && (_draggedItem.HasValue || _draggedProperty >= 0))
        {
            FinishDrag();
        }
        else if (e.type == EventType.ScrollWheel)
        {
            float direction = -Mathf.Sign(e.delta.y);
            if (Editor.Contains(mouse))
            {
                for (int i = 0; i < PropertyCount; i++)
                {
                    if (!PropertyRow(i).Contains(mouse))
                        continue;
                    var property = Property(i);
                    float increment = i < 2 || property.Label == "Rotação" ? 1f : 0.01f;
                    SetProperty(i, property.Value + direction * increment * (e.shift ? 5f : 1f), save: true);
                    break;
                }
            }
            else if (_inspector == Inspector.Visual)
            {
                SetProperty(2, Size(_selection) + direction * (e.shift ? 0.10f : 0.02f), save: true);
            }
        }
        else
            return;
        e.Use();
    }

    private Vector2 Position(Item item) => IsRoot(item)
        ? _roots.Position(item == Item.RightRoot)
        : _placements[(int)item].Offset;

    private void Move(Item item, Vector2 position)
    {
        if (IsRoot(item))
            _roots.Move(item == Item.RightRoot, position);
        else
            _placements[(int)item].Offset = ClampOffset(item, position);
    }

    private void SavePosition(Item item)
    {
        if (IsRoot(item))
            _roots.SavePosition(item == Item.RightRoot);
        else
            _placements[(int)item].Save();
    }

    private void EnsureSelection()
    {
        if (_visible.Contains(_selection))
            return;
        foreach (Item item in Items)
        {
            if (IsRoot(item) != _editingRoots || !_visible.Contains(item))
                continue;
            Select(item);
            return;
        }
    }

    private void SelectRelative(int direction)
    {
        int index = (int)_selection;
        for (int i = 0; i < Items.Length; i++)
        {
            index = (index + direction + Items.Length) % Items.Length;
            Item item = Items[index];
            if (IsRoot(item) != _editingRoots || !_visible.Contains(item))
                continue;
            Select(item);
            return;
        }
    }

    private static Rect ScreenButton(int index) => new(44f + 60f * index, 595f, 57f, 21f);
    private static Rect ItemButton(int index) => new(44f + 119f * (index % 2), 621f + 16f * (index / 2), 115f, 15f);
    private Rect PropertyRow(int index) => new(291f, (_inspector == Inspector.Sound ? 668f : 619f) + index * 20f, 285f, 18f);
    private Rect Track(int index) => new(383f, PropertyRow(index).y, 134f, 18f);
    private Rect ValueBox(int index) => index == SoundNameProperty ? SoundNameBox : new(523f, PropertyRow(index).y, 53f, 18f);
    private static Rect TopLayerButton(int index) => new(350f + index * 32f, 761f, 30f, 23f);
    private static Rect SoundButton(int index) => new(291f + index * 86f, 619f, 82f, 21f);
    private MultiplayerMenuAssetSettings.Sound SelectedSound => Sound(_selection, _soundIndex);

    private void StartValueEdit(int property)
    {
        _editedProperty = property;
        _invalidValue = false;
        _valueEditor ??= new TextEditor();
        _valueEditor.text = property == SoundNameProperty ? SelectedSound.Event ?? string.Empty : Property(property).DisplayNumber;
        _valueEditor.SelectAll();
    }

    internal bool CancelValueEdit()
    {
        if (_editedProperty < 0)
            return false;
        _editedProperty = -1;
        _invalidValue = false;
        _valueEditor.text = string.Empty;
        return true;
    }

    private bool CommitValueEdit()
    {
        if (_editedProperty == SoundNameProperty)
        {
            string path = _valueEditor.text.Trim();
            if (path.IndexOfAny(new[] { '\r', '\n', '\t' }) >= 0)
                return false;
            SelectedSound.EventOverride = path == SelectedSound.NativeEvent ? string.Empty : path;
            CancelValueEdit();
            return true;
        }
        var property = Property(_editedProperty);
        string text = _valueEditor.text.Trim();
        if (property.Unit.Length > 0 && text.EndsWith(property.Unit, StringComparison.Ordinal))
            text = text.Substring(0, text.Length - property.Unit.Length).TrimEnd();

        const NumberStyles style = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;
        if (!float.TryParse(text.Replace(',', '.'), style, CultureInfo.InvariantCulture, out float value) ||
            float.IsNaN(value) || float.IsInfinity(value))
            return false;

        if (property.IsPercentage)
            value /= 100f;
        SetProperty(_editedProperty, Mathf.Clamp(value, property.Min, property.Max), save: true);
        CancelValueEdit();
        return true;
    }

    private void FinishValueEdit()
    {
        if (_editedProperty >= 0 && !CommitValueEdit())
            CancelValueEdit();
    }

    private bool HandleValueInput(Event e, Vector2 mouse)
    {
        if (_editedProperty < 0)
            return false;
        if (e.type == EventType.MouseDown && e.button == 0)
        {
            if (ValueBox(_editedProperty).Contains(mouse))
                _valueEditor.SelectAll();
            else
            {
                FinishValueEdit();
                return false;
            }
        }
        else if (e.type == EventType.ScrollWheel)
        {
            FinishValueEdit();
            return false;
        }
        else if (e.type == EventType.KeyDown)
        {
            if (e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter)
            {
                _invalidValue = !CommitValueEdit();
            }
            else if (e.keyCode == KeyCode.Tab)
            {
                int next = _editedProperty == SoundNameProperty ? 0 :
                    (_editedProperty + (e.shift ? PropertyCount - 1 : 1)) % PropertyCount;
                if (CommitValueEdit())
                    StartValueEdit(next);
                else
                    _invalidValue = true;
            }
            else
            {
                string previous = _valueEditor.text;
                int cursor = _valueEditor.cursorIndex;
                int anchor = _valueEditor.selectIndex;
                char typed = e.character;
                bool validCharacter = _editedProperty == SoundNameProperty ? !char.IsControl(typed) :
                    (typed >= '0' && typed <= '9') || typed == ',' || typed == '.' || typed == '-' || typed == '+';
                if (!_valueEditor.HandleKeyEvent(e) && validCharacter)
                    _valueEditor.Insert(typed);
                if (_valueEditor.text.Length > (_editedProperty == SoundNameProperty ? 160 : 16))
                {
                    _valueEditor.text = previous;
                    _valueEditor.cursorIndex = cursor;
                    _valueEditor.selectIndex = anchor;
                }
                if (_valueEditor.text != previous)
                    _invalidValue = false;
            }
        }
        else
            return false;
        e.Use();
        return true;
    }

    private void HandleEditorClick(Vector2 mouse)
    {
        if (ExitButton.Contains(mouse))
            ExitRequested = true;
        else if (CopyButton.Contains(mouse))
            CopyLayout();
        else if (ResetButton.Contains(mouse))
            ResetSelection();
        else if (PanelTab.Contains(mouse))
            SelectTab(false);
        else if (RootsTab.Contains(mouse))
            SelectTab(true);
        else if (PositionTab.Contains(mouse))
            _inspector = Inspector.Position;
        else if (VisualTab.Contains(mouse))
            _inspector = Inspector.Visual;
        else if (_sounds[(int)_selection] != null && AudioTab.Contains(mouse))
            _inspector = Inspector.Sound;
        else if (_editingRoots && MotionTab.Contains(mouse))
            _inspector = Inspector.Motion;
        else if (ItemPageCount > 1 && PreviousPage.Contains(mouse))
            _itemPage = Mathf.Max(0, _itemPage - 1);
        else if (ItemPageCount > 1 && NextPage.Contains(mouse))
            _itemPage = Mathf.Min(ItemPageCount - 1, _itemPage + 1);
        else
        {
            if (_inspector == Inspector.Visual)
            {
                if (OriginalLayerButton.Contains(mouse))
                {
                    Effects(_selection).Layer = MultiplayerMenuAssetSettings.OriginalLayer;
                    Effects(_selection).Save();
                    return;
                }
                for (int i = 0; i < TopLayerOrder.Length; i++)
                {
                    if (!TopLayerButton(i).Contains(mouse))
                        continue;
                    Effects(_selection).Layer = i;
                    Effects(_selection).Save();
                    return;
                }
            }
            else if (_inspector == Inspector.Sound)
            {
                if (SoundNameBox.Contains(mouse))
                {
                    StartValueEdit(SoundNameProperty);
                    return;
                }
                if (TestSoundButton.Contains(mouse))
                {
                    TestSound?.Invoke(SelectedSound);
                    return;
                }
                for (int i = 0; i < _sounds[(int)_selection].Length; i++)
                {
                    if (!SoundButton(i).Contains(mouse))
                        continue;
                    _soundIndex = i;
                    return;
                }
            }
            for (int i = 0; !_editingRoots && i < Screens.Length; i++)
            {
                if (!ScreenButton(i).Contains(mouse))
                    continue;
                Preview = (Screen)i;
                _mouseDragSelection = null;
                _visible.Clear();
                _itemPage = 0;
                return;
            }
            int button = 0;
            foreach (Item item in Items)
            {
                if (IsRoot(item) != _editingRoots || !_visible.Contains(item))
                    continue;
                int slot = button++ - _itemPage * ItemsPerPage;
                if (slot >= 0 && slot < ItemsPerPage && ItemButton(slot).Contains(mouse))
                {
                    Select(item);
                    return;
                }
            }
            for (int i = 0; i < PropertyCount; i++)
            {
                if (ValueBox(i).Contains(mouse))
                {
                    StartValueEdit(i);
                    return;
                }
                if (!Track(i).Contains(mouse))
                    continue;
                _draggedProperty = i;
                _positionSliderStartX = PanelPosition.x;
                SlideProperty(mouse.x);
                return;
            }
        }
    }

    private int PropertyCount => _inspector switch { Inspector.Visual => 7, Inspector.Position => 2, _ => 3 };
    private MultiplayerMenuRoots.Setting InspectorSetting(int index) => _inspector switch
    {
        Inspector.Sound => SelectedSound.Settings[index],
        Inspector.Position => _panelPosition[index],
        _ => _roots.Settings[index]
    };

    private EditorProperty Property(int index)
    {
        if (_inspector != Inspector.Visual)
        {
            var setting = InspectorSetting(index);
            return new(setting.Label, setting.Value, setting.Min, setting.Max);
        }
        if (index < 2)
        {
            Vector2 position = Position(_selection);
            GetPositionLimits(_selection, out Vector2 min, out Vector2 max);
            return index == 0 ? new("Posição X", position.x, min.x, max.x) : new("Posição Y", position.y, min.y, max.y);
        }
        var effects = Effects(_selection);
        return index switch
        {
            2 => new("Escala", Size(_selection), 0.5f, 1.5f),
            3 => new("Largura", effects.Stretch.x, 0.5f, 2f),
            4 => new("Altura", effects.Stretch.y, 0.5f, 2f),
            5 => new("Rotação", effects.Angle, -180f, 180f),
            _ => new("Opacidade", effects.Opacity, 0f, 1f)
        };
    }

    private void SetProperty(int index, float value, bool save)
    {
        if (_inspector != Inspector.Visual)
        {
            var setting = InspectorSetting(index);
            setting.Preview(value);
            if (save) setting.Save();
        }
        else if (index < 2)
        {
            Vector2 position = Position(_selection);
            position[index] = Mathf.Round(value * 100f) / 100f;
            Move(_selection, position);
            if (save)
                SavePosition(_selection);
        }
        else if (index == 2)
        {
            Placement placement = _placements[(int)_selection];
            placement.Scale = Mathf.Clamp(Mathf.Round(value * 100f) / 100f, 0.5f, 1.5f);
            if (save)
                placement.Save();
        }
        else
        {
            var effects = Effects(_selection);
            var property = Property(index);
            float rounded = Mathf.Clamp(Mathf.Round(value * 100f) / 100f, property.Min, property.Max);
            switch (index)
            {
                case 3: effects.Stretch.x = rounded; break;
                case 4: effects.Stretch.y = rounded; break;
                case 5: effects.Angle = rounded; break;
                case 6: effects.Opacity = rounded; break;
            }
            if (save) effects.Save();
        }
    }

    private void SlideProperty(float x)
    {
        var property = Property(_draggedProperty);
        Rect track = Track(_draggedProperty);
        float value = Mathf.Lerp(property.Min, property.Max, Mathf.InverseLerp(track.xMin, track.xMax, x));
        SetProperty(_draggedProperty, value, save: false);
    }

    private void ResetSelection()
    {
        if (_inspector == Inspector.Sound)
        {
            SelectedSound.Reset();
            return;
        }
        if (_inspector == Inspector.Motion || _inspector == Inspector.Position)
        {
            for (int i = 0; i < PropertyCount; i++) InspectorSetting(i).Reset();
            return;
        }
        if (_editingRoots)
            _roots.Reset(_selection == Item.RightRoot);
        _placements[(int)_selection].Reset(_selection);
        Effects(_selection).Reset();
    }

    private void CycleLayer()
    {
        var effects = Effects(_selection);
        effects.Layer = (effects.Layer + 1) % TopLayerOrder.Length;
        effects.Save();
    }

    private void CopyLayout()
    {
        FinishDrag();
        var text = new StringBuilder().AppendLine("[MenuLayout]");
        foreach (Item item in Items)
        {
            text.Append(item).Append(" = ").AppendLine(_placements[(int)item].Config.Value);
        }
        text.AppendLine().AppendLine("[MenuAssetEffects]");
        foreach (Item item in Items) Effects(item).CopyTo(text);
        text.AppendLine().AppendLine("[MenuAssetAudio]");
        foreach (Item item in Items)
            if (item != Item.RightRoot && _sounds[(int)item] != null)
                foreach (var sound in _sounds[(int)item]) sound.CopyTo(text);
        _roots.CopyTo(text);
        text.AppendLine().AppendLine("[MenuPosition]");
        foreach (var setting in _panelPosition) setting.CopyTo(text);
        GUIUtility.systemCopyBuffer = text.ToString();
        _copiedUntil = Time.realtimeSinceStartup + 2f;
    }

    private static Vector2 ClampOffset(Item item, Vector2 offset)
    {
        GetPositionLimits(item, out Vector2 min, out Vector2 max);
        return new Vector2(Mathf.Clamp(offset.x, min.x, max.x), Mathf.Clamp(offset.y, min.y, max.y));
    }

    private static void GetPositionLimits(Item item, out Vector2 min, out Vector2 max)
    {
        if (IsRoot(item))
        {
            min = MultiplayerMenuRoots.MinAnchor;
            max = MultiplayerMenuRoots.MaxAnchor;
            return;
        }
        if (item == Item.TopBorder)
        {
            const float halfWidth = MultiplayerMenuArt.Width * 0.5f;
            const float centerY = MultiplayerMenuArt.TopBorderCenterY;
            min = new Vector2(-halfWidth, -MultiplayerMenuArt.TopInset - centerY);
            max = new Vector2(halfWidth, MultiplayerMenuArt.Height - centerY);
            return;
        }
        min = new Vector2(-MultiplayerMenuArt.Width, -MultiplayerMenuArt.Height);
        max = new Vector2(MultiplayerMenuArt.Width, MultiplayerMenuArt.Height);
    }

    internal void DrawEditor(Action<Rect, Texture, Color> art, Action<Rect, string, int> label,
        Action<Rect, TextEditor> drawValueEdit, bool shortcutEnabled)
    {
        if (_visible.Count == 0)
            return;
        EnsureSelection();

        Rect bounds = _bounds[(int)_selection];
        bool copied = _copiedUntil > Time.realtimeSinceStartup;
        var gold = new Color32(245, 200, 101, 255);
        var background = new Color32(26, 17, 13, 250);
        var white = Texture2D.whiteTexture;
        if (_inspector != Inspector.Position)
        {
            art(new Rect(bounds.xMin, bounds.yMin, bounds.width, 2f), white, gold);
            art(new Rect(bounds.xMin, bounds.yMax - 2f, bounds.width, 2f), white, gold);
            art(new Rect(bounds.xMin, bounds.yMin, 2f, bounds.height), white, gold);
            art(new Rect(bounds.xMax - 2f, bounds.yMin, 2f, bounds.height), white, gold);
        }
        art(Editor, white, background);
        void Button(Rect rect, string text, int size, bool selected = false)
        {
            art(rect, white, selected ? new Color32(101, 65, 30, 255) : new Color32(58, 39, 27, 255));
            label(rect, text, size);
        }
        Button(PanelTab, "Painel", 15, !_editingRoots && _inspector != Inspector.Position);
        Button(RootsTab, "Raízes", 15, _editingRoots && _inspector != Inspector.Position);
        Button(PositionTab, "Posição geral", 12, _inspector == Inspector.Position);
        Button(ResetButton, "Restaurar", 13);
        Button(CopyButton, copied ? "Copiado" : "Copiar tudo", 13, copied);
        Button(ExitButton, shortcutEnabled ? "Sair (F8)" : "Sair", 13);
        art(new Rect(284f, 596f, 1f, 187f), white, new Color32(101, 65, 30, 255));

        if (_editingRoots)
            label(new Rect(44f, 595f, 235f, 21f), "Escolha a base para mover ou mudar a camada", 12);
        else
            for (int i = 0; i < Screens.Length; i++)
                Button(ScreenButton(i), Screens[i], 12, (int)Preview == i);
        int pageCount = ItemPageCount;
        _itemPage = Mathf.Clamp(_itemPage, 0, pageCount - 1);
        int button = 0;
        foreach (Item item in Items)
            if (IsRoot(item) == _editingRoots && _visible.Contains(item))
            {
                int slot = button++ - _itemPage * ItemsPerPage;
                if (slot >= 0 && slot < ItemsPerPage)
                    Button(ItemButton(slot), Labels[(int)item], 12, item == _selection);
            }
        if (pageCount > 1)
        {
            Button(PreviousPage, "Anterior", 10);
            Button(NextPage, "Próxima", 10);
            label(new Rect(102f, 782f, 117f, 14f), $"{_itemPage + 1}/{pageCount}", 10);
        }

        Button(VisualTab, "Visual", 13, _inspector == Inspector.Visual);
        if (_sounds[(int)_selection] != null) Button(AudioTab, "Som", 13, _inspector == Inspector.Sound);
        if (_editingRoots) Button(MotionTab, "Animação", 13, _inspector == Inspector.Motion);
        if (_inspector == Inspector.Sound)
        {
            if (_editingRoots)
                label(SoundButton(0), "Movimento", 12);
            else
            {
                Button(SoundButton(0), "Destaque", 12, _soundIndex == 0);
                Button(SoundButton(1), "Clique", 12, _soundIndex == 1);
            }
            if (!string.IsNullOrEmpty(SelectedSound.Event)) Button(TestSoundButton, "Ouvir", 12);
            if (_editedProperty == SoundNameProperty)
            {
                art(SoundNameBox, white, new Color32(101, 65, 30, 255));
                drawValueEdit(SoundNameBox, _valueEditor);
            }
            else
            {
                string soundName = SelectedSound.Event ?? "Som nativo ainda não carregado";
                if (soundName.Length > 47) soundName = "…" + soundName.Substring(soundName.Length - 46);
                Button(SoundNameBox, soundName, 11);
            }
            if (_editingRoots)
                label(new Rect(291f, 735f, 285f, 18f), "Som compartilhado pelas duas raízes", 12);
        }
        else if (_inspector == Inspector.Motion)
            label(new Rect(291f, 685f, 285f, 19f), "A animação é compartilhada pelas duas raízes", 12);
        for (int i = 0; i < PropertyCount; i++)
        {
            var property = Property(i);
            Rect track = Track(i);
            float x = Mathf.Lerp(track.xMin, track.xMax, Mathf.InverseLerp(property.Min, property.Max, property.Value));
            art(new Rect(track.x, track.center.y - 2f, track.width, 4f), white, new Color32(97, 70, 47, 255));
            art(new Rect(track.x, track.center.y - 2f, x - track.x, 4f), white, new Color32(152, 105, 54, 255));
            art(new Rect(x - 3f, track.y + 2f, 6f, track.height - 4f), white, gold);
            label(new Rect(291f, track.y, 85f, 18f), property.Label, 13);
            Rect value = ValueBox(i);
            if (i == _editedProperty)
            {
                art(value, white, _invalidValue ? new Color32(102, 38, 32, 255) : new Color32(101, 65, 30, 255));
                drawValueEdit(value, _valueEditor);
            }
            else
                Button(value, property.DisplayNumber + property.Unit, 13);
        }
        if (_inspector == Inspector.Visual)
        {
            int current = Effects(_selection).Layer;
            Button(OriginalLayerButton, "Original", 10, current < 0);
            for (int i = 0; i < TopLayerOrder.Length; i++)
                Button(TopLayerButton(i), i.ToString(CultureInfo.InvariantCulture), 13, i == current);
            string layer = current < 0 ? "Camada original" : TopLayerDescriptions[current];
            label(new Rect(291f, 784f, 285f, 13f), _invalidValue ? "Valor inválido" : layer, 10);
        }
        else if (_invalidValue)
            label(new Rect(291f, 755f, 285f, 17f), "Valor inválido", 12);
    }
}
