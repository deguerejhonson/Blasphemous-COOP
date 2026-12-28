using System;
using UnityEngine;
using LayoutItem = Blasphemous.Multiplayer.Client.Network.MultiplayerMenuLayout.Item;

namespace Blasphemous.Multiplayer.Client.Network;

internal sealed class MultiplayerMenuBirds
{
    private const int BirdCount = 3;
    private const float RestSeconds = 7f;
    private const float HopSeconds = 1.65f;
    private static readonly Vector2[] Perches =
    {
        new Vector2(39f, 14f), new Vector2(580f, 14f),
        new Vector2(536f, 210f), new Vector2(82f, 210f),
        new Vector2(85f, 494f), new Vector2(532f, 494f)
    };
    private static readonly Vector2[] Sky =
    {
        new Vector2(50f, -30f), new Vector2(306f, -48f), new Vector2(567f, -35f),
        new Vector2(152f, -35f), new Vector2(478f, -52f), new Vector2(300f, -40f)
    };

    private readonly Vector2[] flightStarts = new Vector2[BirdCount];
    private FlightStage stage;
    private float elapsed;
    private int outing;

    internal bool Visible => stage != FlightStage.Hidden;
    internal MultiplayerMenuLayout Layout { get; set; }

    internal void Reset() => stage = FlightStage.Hidden;

    internal void SetOpen(bool open)
    {
        if (!open && !Visible)
            return;

        for (int i = 0; i < BirdCount; i++)
            flightStarts[i] = Visible ? Sample(i).Position : Sky[i];
        if (open)
            outing++;
        stage = open ? FlightStage.Arriving : FlightStage.Departing;
        elapsed = 0f;
    }

    internal void Update(float delta)
    {
        if (!Visible)
            return;

        elapsed += delta;
        if (stage == FlightStage.Arriving && elapsed >= 1.58f)
        {
            stage = FlightStage.Roaming;
            elapsed = 0f;
        }
        else if (stage == FlightStage.Departing && elapsed >= 1.08f)
        {
            stage = FlightStage.Hidden;
        }
    }

    internal void Draw(MultiplayerMenuArt art, float panelTop, Action<Rect, Texture, Color, Rect> draw,
        Action<LayoutItem, Rect, int, Action> asset)
    {
        if (!Visible)
            return;

        for (int i = 0; i < BirdCount; i++)
        {
            BirdPose pose = Sample(i);
            Vector2 local = pose.Position - Vector2.up * panelTop;
            var bounds = new Rect(local.x - 18f, local.y - (pose.Flying ? 36f : 24f), 36f, pose.Flying ? 36f : 24f);
            float time = elapsed + i * 0.19f;
            asset((LayoutItem)((int)LayoutItem.BirdOne + i), bounds, 10,
                () => art.DrawBird(local, pose.Flying, pose.FaceRight, time, draw));
        }
    }

    private BirdPose Sample(int index)
    {
        int firstPerch = index * 2;
        if (stage == FlightStage.Arriving)
        {
            Vector2 target = Perch(firstPerch);
            float progress = Mathf.Clamp01((elapsed - index * 0.19f) / 1.2f);
            return progress < 1f ? Flight(flightStarts[index], target, progress, 0f) : Landed(firstPerch, index, 0);
        }
        if (stage == FlightStage.Departing)
        {
            Vector2 target = Sky[BirdCount + index];
            float progress = Mathf.Clamp01(elapsed / (0.8f + index * 0.14f));
            return Flight(flightStarts[index], target, progress, 0f);
        }

        float clock = Mathf.Max(0f, elapsed - index * 0.65f);
        const float interval = RestSeconds + HopSeconds;
        int hop = Mathf.FloorToInt(clock / interval);
        int current = (firstPerch + hop) % Perches.Length;
        float phase = clock % interval;
        if (phase < RestSeconds)
            return Landed(current, index, hop);

        int next = (current + 1) % Perches.Length;
        return Flight(Perch(current), Perch(next), (phase - RestSeconds) / HopSeconds, 52f);
    }

    private BirdPose Landed(int perch, int bird, int hop)
    {
        Vector2 point = Perch(perch);
        bool faceRight = point.x < MultiplayerMenuArt.Width * 0.5f;
        if (perch >= 4 || ((perch == 2 || perch == 3) && (outing + bird + hop) % 2 == 0))
            faceRight = !faceRight;
        return new BirdPose(point, false, faceRight);
    }

    private Vector2 Perch(int index)
    {
        Vector2 point = Perches[index];
        bool left = point.x < MultiplayerMenuArt.Width * 0.5f;
        Rect border = left ? MultiplayerMenuArt.LeftBorder : MultiplayerMenuArt.RightBorder;
        return Layout.PlacePoint(left ? LayoutItem.LeftBorder : LayoutItem.RightBorder, point, border)
            + Vector2.up * MultiplayerMenuArt.TopInset;
    }

    private static BirdPose Flight(Vector2 from, Vector2 to, float progress, float arc)
    {
        Vector2 point = Vector2.Lerp(from, to, Mathf.SmoothStep(0f, 1f, progress));
        point.y -= Mathf.Sin(Mathf.PI * progress) * arc;
        return new BirdPose(point, true, to.x >= from.x);
    }

    private enum FlightStage { Hidden, Arriving, Roaming, Departing }

    private struct BirdPose
    {
        internal readonly Vector2 Position;
        internal readonly bool Flying;
        internal readonly bool FaceRight;

        internal BirdPose(Vector2 position, bool flying, bool faceRight)
        {
            Position = position;
            Flying = flying;
            FaceRight = faceRight;
        }
    }
}
