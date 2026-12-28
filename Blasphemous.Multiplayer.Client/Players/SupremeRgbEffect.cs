using UnityEngine;
using UnityEngine.UI;

namespace Blasphemous.Multiplayer.Client.Players;

internal sealed class SupremeRgbEffect : BaseMeshEffect
{
    private const float LoopSeconds = 2.7f;
    private static readonly Color32[] Colors =
    {
        new Color32(255, 119, 116, 255), new Color32(255, 213, 127, 255),
        new Color32(211, 244, 132, 255), new Color32(119, 236, 142, 255),
        new Color32(189, 153, 255, 255), new Color32(255, 145, 203, 255)
    };
    private float nextUpdate;

    internal static float Phase => Mathf.Repeat(Time.unscaledTime / LoopSeconds, 1f);

    internal static Color Sample(float phase)
    {
        float step = Mathf.Repeat(phase, 1f) * Colors.Length;
        int first = Mathf.FloorToInt(step);
        return Color.Lerp(Colors[first], Colors[(first + 1) % Colors.Length], Mathf.SmoothStep(0f, 1f, step - first));
    }

    internal static void Apply(Text label, bool enabled)
    {
        var effect = label.GetComponent<SupremeRgbEffect>();
        if (enabled && effect == null)
            effect = label.gameObject.AddComponent<SupremeRgbEffect>();
        if (effect != null && effect.enabled != enabled)
            effect.enabled = enabled;
    }

    private void Update()
    {
        if (graphic.canvas?.isActiveAndEnabled != true || !graphic.isActiveAndEnabled || Time.unscaledTime < nextUpdate)
            return;

        nextUpdate = Time.unscaledTime + 1f / 24f;
        graphic.SetVerticesDirty();
    }

    public override void ModifyMesh(VertexHelper mesh)
    {
        if (!IsActive() || mesh.currentVertCount == 0)
            return;

        var vertex = new UIVertex();
        float left = float.PositiveInfinity;
        float right = float.NegativeInfinity;
        float bottom = float.PositiveInfinity;
        float top = float.NegativeInfinity;
        for (int i = 0; i < mesh.currentVertCount; i++)
        {
            mesh.PopulateUIVertex(ref vertex, i);
            left = Mathf.Min(left, vertex.position.x);
            right = Mathf.Max(right, vertex.position.x);
            bottom = Mathf.Min(bottom, vertex.position.y);
            top = Mathf.Max(top, vertex.position.y);
        }

        float phase = Phase;
        for (int i = 0; i < mesh.currentVertCount; i++)
        {
            mesh.PopulateUIVertex(ref vertex, i);
            float x = Mathf.InverseLerp(left, right, vertex.position.x);
            float y = Mathf.InverseLerp(bottom, top, vertex.position.y);
            vertex.color = (Color)vertex.color * Sample(phase + x * 0.28f + y * 0.12f);
            mesh.SetUIVertex(vertex, i);
        }
    }
}
