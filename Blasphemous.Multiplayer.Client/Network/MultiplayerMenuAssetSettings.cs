using System.Globalization;
using System.Text;
using BepInEx.Configuration;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.Network;

internal sealed class MultiplayerMenuAssetSettings
{
    internal const int OriginalLayer = -1;
    private readonly ConfigEntry<string> _entry;
    private readonly float _defaultOpacity;
    private readonly int _defaultLayer;
    private readonly Vector2 _defaultStretch;
    private readonly float _defaultAngle;
    internal Vector2 Stretch = Vector2.one;
    internal float Angle;
    internal float Opacity;
    internal int Layer;

    internal MultiplayerMenuAssetSettings(ConfigFile config, string key, float defaultOpacity, int defaultLayer,
        Vector2 oldStretch, float oldAngle, float oldOpacity, int oldLayer, Vector2 defaultStretch, float defaultAngle)
    {
        _defaultOpacity = defaultOpacity;
        _defaultLayer = defaultLayer;
        _defaultStretch = defaultStretch;
        _defaultAngle = defaultAngle;
        _entry = config.Bind("MenuAssetEffects", key, "");
        Stretch = oldStretch;
        Angle = oldAngle;
        Opacity = oldOpacity;
        Layer = oldLayer;
        string[] parts = _entry.Value.Split(',');
        if (parts.Length != 5)
            return;
        Stretch = new Vector2(Read(parts[0], oldStretch.x, 0.5f, 2f), Read(parts[1], oldStretch.y, 0.5f, 2f));
        Angle = Read(parts[2], oldAngle, -180f, 180f);
        Opacity = Read(parts[3], oldOpacity, 0f, 1f);
        if (int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out int layer) && layer >= -1 && layer <= 6)
            Layer = layer;
    }

    private static float Read(string text, float fallback, float min, float max) =>
        float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) && !float.IsNaN(value)
            ? Mathf.Clamp(value, min, max) : fallback;

    private string Export() => string.Format(CultureInfo.InvariantCulture, "{0:0.##},{1:0.##},{2:0.##},{3:0.##},{4}",
        Stretch.x, Stretch.y, Angle, Opacity, Layer);

    internal void Save() => _entry.Value = Export();

    internal void Reset()
    {
        Stretch = _defaultStretch;
        Angle = _defaultAngle;
        Opacity = _defaultOpacity;
        Layer = _defaultLayer;
        Save();
    }

    internal void CopyTo(StringBuilder output) => output.Append(_entry.Definition.Key).Append(" = ").AppendLine(Export());

    internal sealed class Sound
    {
        private readonly ConfigEntry<string> _event;
        internal string NativeEvent;
        internal string Event => string.IsNullOrEmpty(_event.Value) ? NativeEvent : _event.Value;
        internal string EventOverride { get => _event.Value; set => _event.Value = value; }
        internal readonly MultiplayerMenuRoots.Setting[] Settings;
        internal float Delay => Settings[0].Value;
        internal float Volume => Settings[1].Value;
        internal float Pitch => Settings[2].Value;

        internal Sound(ConfigFile config, string key, float delay = 0f, string nativeEvent = null, bool rootMotion = false)
        {
            const string section = "MenuAssetAudio";
            NativeEvent = nativeEvent;
            _event = config.Bind(section, key + "Event", "");
            Settings = new[]
            {
                new MultiplayerMenuRoots.Setting(config, key + "Delay", "Atraso (s)", delay, rootMotion ? -0.5f : 0f, 2f, section),
                new MultiplayerMenuRoots.Setting(config, key + "Volume", "Volume", 1f, 0f, 2f, section),
                new MultiplayerMenuRoots.Setting(config, key + "Pitch", "Tom", 1f, 0.5f, 2f, section)
            };
        }

        internal void Reset()
        {
            _event.Value = string.Empty;
            foreach (var setting in Settings) setting.Reset();
        }

        internal void CopyTo(StringBuilder output)
        {
            output.Append(_event.Definition.Key).Append(" = ").AppendLine(_event.Value);
            foreach (var setting in Settings) setting.CopyTo(output);
        }
    }
}
