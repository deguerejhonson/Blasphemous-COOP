using System;
using System.Globalization;
using System.Text;
using BepInEx.Configuration;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.Network;

internal sealed class MultiplayerMenuRoots
{
    private static readonly Vector2 DefaultLeft = new(51.4f, 22.2f);
    private static readonly Vector2 DefaultRight = new(568f, 22.2f);

    internal enum RootLayer { BehindPanel, OverFrame, OverBirds, BehindSideBorders }

    internal sealed class Setting
    {
        private readonly ConfigEntry<float> _entry;
        internal readonly string Label;
        internal readonly float Min, Max;
        internal float Value { get; private set; }

        internal Setting(ConfigFile config, string key, string label, float initial, float min, float max, string section = "MenuRoots")
        {
            _entry = config.Bind(section, key, initial);
            Label = label;
            Min = min;
            Max = max;
            Value = Mathf.Clamp(float.IsNaN(_entry.Value) ? initial : _entry.Value, min, max);
        }

        internal void Preview(float value) => Value = Mathf.Clamp(Mathf.Round(value * 100f) / 100f, Min, Max);
        internal void Save() => _entry.Value = Value;
        internal void Reset()
        {
            Preview((float)_entry.DefaultValue);
            Save();
        }
        internal void CopyTo(StringBuilder text) =>
            text.Append(_entry.Definition.Key).Append(" = ").AppendLine(Value.ToString("0.00", CultureInfo.InvariantCulture));
    }

    private readonly ConfigEntry<float> _leftX, _leftY, _rightX, _rightY;
    private readonly ConfigEntry<RootLayer> _leftLayer, _rightLayer;
    internal readonly Setting[] Settings;

    internal Vector2 Left { get; private set; }
    internal Vector2 Right { get; private set; }
    internal float Duration => Settings[0].Value;
    internal float Scale => Settings[1].Value;
    internal float Retraction => Settings[2].Value;
    internal float SoundLead => Settings[3].Value;
    internal RootLayer LeftLayer => _leftLayer.Value;
    internal RootLayer RightLayer => _rightLayer.Value;

    internal MultiplayerMenuRoots(ConfigFile config)
    {
        const string section = "MenuRoots";
        _leftX = config.Bind(section, "LeftX", DefaultLeft.x);
        _leftY = config.Bind(section, "LeftY", DefaultLeft.y);
        _rightX = config.Bind(section, "RightX", DefaultRight.x);
        _rightY = config.Bind(section, "RightY", DefaultRight.y);
        _leftLayer = config.Bind(section, "LeftLayer", RootLayer.BehindSideBorders);
        _rightLayer = config.Bind(section, "RightLayer", RootLayer.BehindSideBorders);
        Left = ClampAnchor(new Vector2(_leftX.Value, _leftY.Value));
        Right = ClampAnchor(new Vector2(_rightX.Value, _rightY.Value));
        Settings = new[]
        {
            new Setting(config, "DurationSeconds", "Descida (s)", 0.85f, 0.45f, 1.40f),
            new Setting(config, "ThicknessScale", "Espessura", 1f, 0.45f, 1.10f),
            new Setting(config, "CloseTimeFactor", "Tempo subida", 0.90f, 0.75f, 1.25f),
            new Setting(config, "SoundLeadSeconds", "Som antes (s)", 0.10f, 0f, 0.25f)
        };
    }

    internal Vector2 Position(bool right) => right ? Right : Left;
    internal static readonly Vector2 MinAnchor = new(0f, -MultiplayerMenuArt.TopInset);
    internal static readonly Vector2 MaxAnchor = new(MultiplayerMenuArt.Width, MultiplayerMenuArt.Height);

    internal void Move(bool right, Vector2 point)
    {
        if (right)
            Right = ClampAnchor(point);
        else
            Left = ClampAnchor(point);
    }

    internal void SavePosition(bool right)
    {
        if (right)
        {
            _rightX.Value = Right.x;
            _rightY.Value = Right.y;
        }
        else
        {
            _leftX.Value = Left.x;
            _leftY.Value = Left.y;
        }
    }

    internal void Reset(bool right)
    {
        Move(right, right ? DefaultRight : DefaultLeft);
        SavePosition(right);
        (right ? _rightLayer : _leftLayer).Value = RootLayer.BehindSideBorders;
    }

    internal void CopyTo(StringBuilder text)
    {
        text.AppendLine().AppendLine("[MenuRoots]");
        text.AppendFormat(CultureInfo.InvariantCulture,
            "LeftX = {0:0.##}\nLeftY = {1:0.##}\nRightX = {2:0.##}\nRightY = {3:0.##}\nLeftLayer = {4}\nRightLayer = {5}\n",
            Left.x, Left.y, Right.x, Right.y, LeftLayer, RightLayer);
        foreach (Setting setting in Settings)
            setting.CopyTo(text);
    }

    private static Vector2 ClampAnchor(Vector2 point) =>
        new(Mathf.Clamp(point.x, MinAnchor.x, MaxAnchor.x), Mathf.Clamp(point.y, MinAnchor.y, MaxAnchor.y));
}
