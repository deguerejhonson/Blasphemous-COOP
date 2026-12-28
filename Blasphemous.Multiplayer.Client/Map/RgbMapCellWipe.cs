using System.Collections.Generic;
using Blasphemous.Multiplayer.Client.Players;
using UnityEngine;
using UnityEngine.UI;

namespace Blasphemous.Multiplayer.Client.Map;

internal sealed class RgbMapCellWipe : BaseMeshEffect
{
    private const int BandCount = 6;
    private const float HighlightStrength = 0.55f;
    private readonly List<UIVertex> _source = new();
    private readonly List<UIVertex> _output = new();
    private readonly List<UIVertex> _polygon = new(6);
    private readonly List<UIVertex> _clipped = new(6);
    private float _nextUpdate;
    private Vector2 _minimum;
    private Vector2 _size;

    internal static void SetActive(Image cell, bool active)
    {
        var effect = cell.GetComponent<RgbMapCellWipe>();
        if (active && effect == null)
            effect = cell.gameObject.AddComponent<RgbMapCellWipe>();
        if (effect != null && effect.enabled != active)
            effect.enabled = active;
    }

    private void Update()
    {
        if (Time.unscaledTime < _nextUpdate || graphic.canvas?.isActiveAndEnabled != true)
            return;
        _nextUpdate = Time.unscaledTime + 1f / 24f;
        graphic.SetVerticesDirty();
    }

    public override void ModifyMesh(VertexHelper mesh)
    {
        if (!IsActive() || mesh.currentVertCount == 0)
            return;

        _source.Clear();
        _output.Clear();
        mesh.GetUIVertexStream(_source);
        if (_source.Count == 0)
            return;
        _minimum = _source[0].position;
        Vector2 maximum = _minimum;
        foreach (var vertex in _source)
        {
            _minimum = Vector2.Min(_minimum, vertex.position);
            maximum = Vector2.Max(maximum, vertex.position);
        }
        _size = maximum - _minimum;
        if (_size.x <= 0f || _size.y <= 0f)
            return;

        float phase = SupremeRgbEffect.Phase;
        float offset = phase * BandCount;
        int firstBand = Mathf.FloorToInt(-offset);
        for (int band = firstBand; band <= firstBand + BandCount; band++)
        {
            float lower = (band + offset) / BandCount;
            float upper = (band + 1 + offset) / BandCount;
            for (int triangle = 0; triangle < _source.Count; triangle += 3)
            {
                _polygon.Clear();
                _polygon.Add(_source[triangle]);
                _polygon.Add(_source[triangle + 1]);
                _polygon.Add(_source[triangle + 2]);
                Clip(_polygon, _clipped, lower, true);
                Clip(_clipped, _polygon, upper, false);

                for (int i = 1; i + 1 < _polygon.Count; i++)
                {
                    AddTinted(_polygon[0], phase);
                    AddTinted(_polygon[i], phase);
                    AddTinted(_polygon[i + 1], phase);
                }
            }
        }

        mesh.Clear();
        mesh.AddUIVertexTriangleStream(_output);
    }

    private float Diagonal(Vector3 point) =>
        1f - ((point.x - _minimum.x) / _size.x + (point.y - _minimum.y) / _size.y) * 0.5f;

    private void Clip(List<UIVertex> source, List<UIVertex> output, float edge, bool keepAbove)
    {
        output.Clear();
        if (source.Count == 0)
            return;
        var previous = source[source.Count - 1];
        float previousDiagonal = Diagonal(previous.position);
        bool previousInside = keepAbove ? previousDiagonal >= edge : previousDiagonal <= edge;
        foreach (var current in source)
        {
            float currentDiagonal = Diagonal(current.position);
            bool inside = keepAbove ? currentDiagonal >= edge : currentDiagonal <= edge;
            if (inside != previousInside)
            {
                float fraction = (edge - previousDiagonal) / (currentDiagonal - previousDiagonal);
                var crossing = previous;
                crossing.position = Vector3.LerpUnclamped(previous.position, current.position, fraction);
                crossing.uv0 = previous.uv0 + (current.uv0 - previous.uv0) * fraction;
                crossing.uv1 = previous.uv1 + (current.uv1 - previous.uv1) * fraction;
                crossing.color = Color32.Lerp(previous.color, current.color, fraction);
                output.Add(crossing);
            }
            if (inside)
                output.Add(current);
            previous = current;
            previousDiagonal = currentDiagonal;
            previousInside = inside;
        }
    }

    private void AddTinted(UIVertex vertex, float phase)
    {
        vertex.color = Highlight(vertex.color, SupremeRgbEffect.Sample(Diagonal(vertex.position) - phase));
        _output.Add(vertex);
    }

    internal static Color Highlight(Color original, Color tint)
    {
        tint.a = original.a;
        return Color.Lerp(original, tint, HighlightStrength);
    }
}
