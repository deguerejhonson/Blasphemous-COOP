using Blasphemous.ModdingAPI;
using CreativeSpore.SmartColliders;
using Framework.Managers;
using Framework.Map;
using Gameplay.GameControllers.Penitent;
using Gameplay.UI;
using Gameplay.UI.Others.MenuLogic;
using Gameplay.UI.Widgets;
using HarmonyLib;
using System.Reflection;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client;

[HarmonyPatch]
internal static class DebugMapTeleport
{
    internal static bool Enabled { get; private set; }
    private static CellData _destination;
    private static bool _changingRoom;
    private static float _travelDeadline;
    private static string _scene;
    private static readonly float[] FloorSamples = { 0.5f, 0.35f, 0.65f, 0.2f, 0.8f };
    private static readonly FieldInfo CurrentCell = AccessTools.Field(typeof(NewMapMenuWidget), "CurrentCell");
    private static readonly MethodInfo UpdateCellData = AccessTools.DeclaredMethod(typeof(NewMapMenuWidget), "UpdateCellData");

    internal static void SetEnabled(bool enabled)
    {
        Enabled = enabled;
        Main.Multiplayer?.MapManager?.QueueDiscoveryUpdate();
    }

    internal static void RefreshSelection(NewMapMenuWidget widget, MapRenderer renderer)
    {
        if (renderer == null || CurrentCell == null || UpdateCellData == null)
            return;
        renderer.ResetSelection();
        CurrentCell.SetValue(widget, null);
        UpdateCellData.Invoke(widget, null);
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(NewMapMenuWidget), nameof(NewMapMenuWidget.SubmitPressed))]
    private static bool KeepNormalSubmit(NewMapMenuWidget __instance, bool ___mapEnabled) =>
        !IsTravelKey(__instance, ___mapEnabled);

    [HarmonyPostfix]
    [HarmonyPatch(typeof(NewMapMenuWidget), "Update")]
    private static void TravelFromSelection(NewMapMenuWidget __instance, CellData ___CurrentCell, bool ___mapEnabled)
    {
        if (_destination == null && ___CurrentCell != null && IsTravelKey(__instance, ___mapEnabled))
            RequestTravel(___CurrentCell);
    }

    private static bool IsTravelKey(NewMapMenuWidget widget, bool mapEnabled) =>
        Enabled && mapEnabled && Input.GetKeyDown(KeyCode.Space) &&
        widget.isActiveAndEnabled && widget.CurrentMapMode == PauseWidget.MapModes.SHOW &&
        widget.CursorElement?.activeInHierarchy == true &&
        widget.ParentWidget?.IsActive() == true && !widget.ParentWidget.IsFading &&
        ConsoleWidget.Instance?.IsEnabled() != true;

    private static void RequestTravel(CellData cell)
    {
        var multiplayer = Main.Multiplayer;
        var levels = Core.LevelManager;
        string scene = cell.ZoneId?.GetLevelName();
        if (multiplayer?.CurrentlyInLevel != true || multiplayer.NetworkManager.IsArriving ||
            Core.Logic?.Penitent == null || Core.Logic.Penitent.Dead || levels?.InsideChangeLevel != false ||
            UIController.instance == null || string.IsNullOrEmpty(scene) || !levels.DEBUG_GetAllLevelsName().Contains(scene))
            return;

        _scene = scene;
        _destination = cell;
        _changingRoom = false;
        _travelDeadline = Time.realtimeSinceStartup + 15f;
        ModLog.Info($"[DebugTeleport] Destino selecionado: {scene}, célula {cell.CellKey}");
        UIController.instance.HidePauseMenu();
    }

    internal static void UpdateTravel()
    {
        if (_destination == null)
            return;
        var levels = Core.LevelManager;
        if (Time.realtimeSinceStartup > _travelDeadline || levels?.currentLevel?.LevelName == "MainMenu")
        {
            ModLog.Warn($"[DebugTeleport] A viagem para {_scene} foi cancelada.");
            _destination = null;
            return;
        }
        if (levels?.InsideChangeLevel != false || Core.Logic?.IsPaused != false ||
            Core.UI?.Fade?.IsActive == true)
            return;
        if (levels.currentLevel?.LevelName != _scene)
        {
            if (!_changingRoom)
            {
                _changingRoom = true;
                levels.ChangeLevel(_scene, false, true, false, null);
            }
            return;
        }
        var penitent = Core.Logic?.Penitent;
        if (penitent == null || penitent.Dead)
            return;

        var cell = _destination;
        _destination = null;
        penitent.Teleport(FindLanding(penitent, cell.Bounding));
        if (Main.Multiplayer.NetworkManager.IsConnected)
            Main.Multiplayer.MainPlayerManager.SendAllLocationData();
        ModLog.Info($"[DebugTeleport] {_scene}, célula {cell.CellKey}");
    }

    private static Vector2 FindLanding(Penitent penitent, Rect bounds)
    {
        var collider = penitent.PlatformCharacterController?.GetComponent<SmartPlatformCollider>();
        if (collider == null)
            return bounds.center;

        float bottomOffset = 0f;
        foreach (Vector3 point in collider.BottomCheckPoints)
            bottomOffset = Mathf.Min(bottomOffset, collider.transform.TransformPoint(point).y - penitent.transform.position.y);
        int layers = collider.LayerCollision | collider.OneWayCollisionDown;
        foreach (float fraction in FloorSamples)
        {
            float x = Mathf.Lerp(bounds.xMin, bounds.xMax, fraction);
            var origin = new Vector2(x, bounds.yMax - 0.25f);
            foreach (var hit in Physics2D.RaycastAll(origin, Vector2.down, Mathf.Max(0f, bounds.height - 0.25f), layers))
            {
                if (hit.collider != null && !hit.collider.isTrigger && hit.normal.y >= 0.5f && hit.distance > 0f)
                {
                    var landing = new Vector2(x, hit.point.y - bottomOffset + 0.15f);
                    if (bounds.Contains(landing))
                        return landing;
                }
            }
        }
        return bounds.center;
    }
}
