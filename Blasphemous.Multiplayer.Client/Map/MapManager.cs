using Blasphemous.Multiplayer.Common;
using Blasphemous.Multiplayer.Common.Enums;
using Blasphemous.Multiplayer.Client.Players;
using Blasphemous.Multiplayer.Client.ProgressSync;
using Framework.Managers;
using Framework.Map;
using Gameplay.UI.Others.MenuLogic;
using HarmonyLib;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using UnityEngine;
using UnityEngine.UI;

namespace Blasphemous.Multiplayer.Client.Map
{
    [HarmonyPatch(typeof(MapRenderer), "Render")]
    internal static class LocalMapColorPatch
    {
        private static void Prefix(MapRenderer __instance, out Color? __state)
        {
            __state = null;
            if (Main.Multiplayer?.NetworkManager.IsConnected != true || __instance.Config == null)
                return;

            Main.Multiplayer.MapManager.RestoreCellColors();
            Main.Multiplayer.MapManager.QueueMapUpdate();
            __state = __instance.Config.PlayerBackgoundColor;
            if (PlayerNameColors.Selected != Protocol.SupremeColorIndex)
                __instance.Config.PlayerBackgoundColor = RgbMapCellWipe.Highlight(__state.Value,
                    PlayerNameColors.Get(PlayerNameColors.Selected));
        }

        private static System.Exception Finalizer(MapRenderer __instance, Color? __state, System.Exception __exception)
        {
            if (__state.HasValue)
                __instance.Config.PlayerBackgoundColor = __state.Value;
            return __exception;
        }
    }

    public class MapManager
    {
        private static readonly System.Reflection.FieldInfo CurrentMap =
            AccessTools.Field(typeof(NewMapManager), "CurrentMap");
        private static readonly System.Reflection.FieldInfo NativeMaps = AccessTools.Field(typeof(NewMapManager), "Maps");
        private CellKey lastSentCell;
        private string lastSentScene;
        private CellKey lastKnownCell;
        private string lastKnownScene;
        private float nextCellCheck;
        private readonly HashSet<string> sessionDiscoveries = new();

        internal void ResetLocalCell()
        {
            lastSentCell = null;
            lastSentScene = null;
            nextCellCheck = 0f;
        }

        internal void ResetSession()
        {
            SessionMapMarks.Reset();
            ResetLocalCell();
            lastKnownCell = null;
            lastKnownScene = null;
            sessionDiscoveries.Clear();
        }

        internal void ReportLocalCell(Vector2 position)
        {
            float now = Time.realtimeSinceStartup;
            if (now < nextCellCheck)
                return;
            nextCellCheck = now + 0.1f;

            string scene = Core.LevelManager?.currentLevel?.LevelName;
            MapData map = GetCurrentMap();
            List<CellData> cells = GetRoomCells(map, scene);
            if (cells == null)
                return;

            CellKey cell = Core.NewMapManager.GetCellKeyFromPosition(scene, position);
            if (cell == null || (scene == lastSentScene && lastSentCell != null &&
                cell.X == lastSentCell.X && cell.Y == lastSentCell.Y))
                return;

            lastSentScene = lastKnownScene = scene;
            lastSentCell = lastKnownCell = cell;
            Main.Multiplayer.NetworkManager.SendMapCell(cell.X, cell.Y);
        }

        private static MapData GetCurrentMap()
        {
            var manager = Core.NewMapManager;
            return manager == null ? null : CurrentMap?.GetValue(manager) as MapData;
        }

        internal static bool HasCell(CellKey key) => GetCurrentMap()?.CellsByCellKey?.ContainsKey(key) == true;

        private static List<CellData> GetRoomCells(MapData map, string scene)
        {
            if (scene == null || scene.Length != 9 || map?.CellsByZone == null)
                return null;

            var zone = new ZoneKey(scene.Substring(0, 3), scene.Substring(3, 3), scene.Substring(6, 3));
            return map.CellsByZone.TryGetValue(zone, out List<CellData> cells) ? cells : null;
        }

        internal static float GetRoomBottom(string scene)
        {
            var cells = GetRoomCells(GetCurrentMap(), scene);
            float bottom = float.PositiveInfinity;
            if (cells != null)
                foreach (var cell in cells)
                    bottom = Mathf.Min(bottom, cell.Bounding.yMin);
            return bottom;
        }

        private static CellKey GetPlayerCell(PlayerStatus player)
        {
            if (player.IsWatchingOtherRoom)
                return null;
            if (player.MapCell.HasValue)
            {
                var cell = player.MapCell.Value;
                return new CellKey(cell.x, cell.y);
            }

            var cells = GetRoomCells(GetCurrentMap(), player.LastMapScene);
            return cells != null && cells.Count > 0 ? cells[cells.Count / 2].CellKey : null;
        }

        internal bool TryGetDirectionToPlayer(PlayerStatus player, out Vector2 direction)
        {
            direction = Vector2.zero;
            var manager = Core.NewMapManager;
            var local = Core.Logic?.Penitent;
            string scene = Core.LevelManager?.currentLevel?.LevelName;
            if (player.IsWatchingOtherRoom || manager == null || local == null || string.IsNullOrEmpty(scene))
                return false;

            MapData current = GetCurrentMap();
            if (TryGetMapDirection(current, scene, local.transform.position, player, out direction))
                return true;
            if (!(NativeMaps?.GetValue(manager) is Dictionary<string, MapData> maps))
                return false;
            foreach (var map in maps.Values)
                if (map != current && TryGetMapDirection(map, scene, local.transform.position, player, out direction))
                    return true;
            return false;
        }

        private bool TryGetMapDirection(MapData map, string localScene, Vector2 localPosition, PlayerStatus remote,
            out Vector2 direction)
        {
            direction = Vector2.zero;
            var localRoom = GetRoomCells(map, localScene);
            var remoteRoom = GetRoomCells(map, remote.LastMapScene);
            CellData origin = null;
            if (localRoom != null)
            {
                foreach (var cell in localRoom)
                    if (cell.Bounding.Contains(localPosition))
                    {
                        origin = cell;
                        break;
                    }
                if (origin == null && localRoom.Count > 0)
                    origin = localRoom[localRoom.Count / 2];
            }
            if (origin == null && lastKnownCell != null)
                origin = FindRoomCell(GetRoomCells(map, lastKnownScene), lastKnownCell.X, lastKnownCell.Y);
            if (origin == null)
                return false;

            var reported = remote.MapCell;
            var target = reported.HasValue ? FindRoomCell(remoteRoom, reported.Value.x, reported.Value.y) : null;
            if (target == null && remoteRoom != null && remoteRoom.Count > 0)
                target = remoteRoom[remoteRoom.Count / 2];
            var previous = remote.LastKnownMapCell;
            if (target == null && previous.HasValue)
                target = FindRoomCell(GetRoomCells(map, remote.LastKnownMapRoom), previous.Value.x, previous.Value.y);
            if (target == null)
                return false;

            Vector2 grid = new Vector2(origin.CellKey.X, origin.CellKey.Y);
            Rect bounds = origin.Bounding;
            if (localRoom != null && localRoom.Contains(origin) && bounds.Contains(localPosition))
            {
                grid.x += Mathf.InverseLerp(bounds.xMin, bounds.xMax, localPosition.x) - 0.5f;
                grid.y += Mathf.InverseLerp(bounds.yMin, bounds.yMax, localPosition.y) - 0.5f;
            }

            // Map cells have an upward Y axis. GUI vectors have a downward Y axis.
            direction = new Vector2(target.CellKey.X - grid.x, grid.y - target.CellKey.Y);
            return direction.sqrMagnitude >= 0.001f;
        }

        private static CellData FindRoomCell(List<CellData> cells, int x, int y)
        {
            if (cells != null)
                foreach (var cell in cells)
                    if (cell.CellKey.X == x && cell.CellKey.Y == y)
                        return cell;
            return null;
        }

        private static string CellDiscoveryId(string map, CellKey key) =>
            string.Format(CultureInfo.InvariantCulture, "cell/{0}/{1}/{2}",
                System.Uri.EscapeDataString(map), key.X, key.Y);

        private static string SecretDiscoveryId(string map, string secret) =>
            "secret/" + System.Uri.EscapeDataString(map) + "/" + System.Uri.EscapeDataString(secret);

        internal void ShareCell(MapData map, CellData cell)
        {
            if (!string.IsNullOrEmpty(map?.Name))
                ShareDiscovery(CellDiscoveryId(map.Name, cell.CellKey));
        }

        internal void ShareSecret(string map, string secret)
        {
            if (!string.IsNullOrEmpty(map) && !string.IsNullOrEmpty(secret))
                ShareDiscovery(SecretDiscoveryId(map, secret));
        }

        private void ShareDiscovery(string id)
        {
            var multiplayer = Main.Multiplayer;
            if (multiplayer.NetworkManager.IsConnected && multiplayer.config.syncSettings.mapCells &&
                !multiplayer.ProgressManager.CurrentlyUpdatingProgress && sessionDiscoveries.Add(id))
                multiplayer.NetworkManager.SendProgress(new ProgressUpdate(id, ProgressType.MapCell, 0));
        }

        internal void ShareInitialDiscoveries()
        {
            var manager = Core.NewMapManager;
            if (manager == null || NativeMaps?.GetValue(manager) is not Dictionary<string, MapData> maps)
                return;
            foreach (var entry in maps)
            {
                if (entry.Value?.Cells != null)
                    foreach (var cell in entry.Value.Cells)
                        if (cell.Revealed)
                            ShareCell(entry.Value, cell);
                if (entry.Value?.Secrets != null)
                    foreach (var secret in entry.Value.Secrets)
                        if (secret.Value.Revealed)
                            ShareSecret(entry.Key, secret.Key);
            }
        }

        internal void RevealSharedDiscovery(string id, bool isSnapshot)
        {
            var manager = Core.NewMapManager;
            if (manager == null || NativeMaps?.GetValue(manager) is not Dictionary<string, MapData> maps)
                return;

            string[] parts = id.Split('/');
            if (parts.Length == 1)
            {
                // Old records lack a map ID. Resolve saved discoveries only against the default map.
                if (isSnapshot && !string.IsNullOrEmpty(manager.DefaultMapID) &&
                    maps.TryGetValue(manager.DefaultMapID, out var legacy) &&
                    int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out int index) &&
                    legacy.Cells != null && index >= 0 && index < legacy.Cells.Count)
                    RevealCell(legacy, legacy.Cells[index]);
                return;
            }

            string mapId = System.Uri.UnescapeDataString(parts[1]);
            if (!maps.TryGetValue(mapId, out var map))
                return;
            if (parts.Length == 3 && parts[0] == "secret")
            {
                string secretId = System.Uri.UnescapeDataString(parts[2]);
                if (map?.Secrets?.ContainsKey(secretId) != true)
                    return;
                sessionDiscoveries.Add(SecretDiscoveryId(mapId, secretId));
                if (manager.SetSecret(mapId, secretId, true))
                    QueueDiscoveryUpdate();
            }
            else if (parts.Length == 4 && parts[0] == "cell" &&
                int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int x) &&
                int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int y) &&
                map?.CellsByCellKey != null && map.CellsByCellKey.TryGetValue(new CellKey(x, y), out var cell))
                RevealCell(map, cell);
        }

        private void RevealCell(MapData map, CellData cell)
        {
            sessionDiscoveries.Add(CellDiscoveryId(map.Name, cell.CellKey));
            if (!cell.Revealed)
            {
                cell.Revealed = true;
                QueueDiscoveryUpdate();
            }
        }

        private bool mapUpdateQueued;
        private bool discoveryUpdateQueued;

        private static readonly System.Reflection.FieldInfo WidgetCells =
            AccessTools.Field(typeof(NewMapMenuWidget), "Cells");
        private static readonly System.Reflection.FieldInfo WidgetCellsByKey =
            AccessTools.Field(typeof(NewMapMenuWidget), "CellsDict");
        private static readonly System.Reflection.FieldInfo WidgetKeysByZone =
            AccessTools.Field(typeof(NewMapMenuWidget), "KeysByZone");
        private static readonly System.Reflection.FieldInfo MapMarksRoot =
            AccessTools.Field(typeof(MapRenderer), "markRoot");

        private static readonly System.Reflection.FieldInfo MapRenderers =
            AccessTools.Field(typeof(NewMapMenuWidget), "MapRenderers");
        private static readonly System.Reflection.FieldInfo CurrentRenderer = AccessTools.Field(typeof(NewMapMenuWidget), "CurrentRenderer");
        private static readonly System.Reflection.FieldInfo MapEnabled = AccessTools.Field(typeof(NewMapMenuWidget), "mapEnabled");
        private static readonly FieldInfo MapScrollRect = AccessTools.Field(typeof(NewMapMenuWidget), "scrollRect");
        private static readonly System.Reflection.FieldInfo RenderedCells =
            AccessTools.Field(typeof(MapRenderer), "CachedImages");
        private readonly Dictionary<Image, Color> originalColors = new();

        public void QueueMapUpdate() => mapUpdateQueued = true;

        internal void QueueDiscoveryUpdate() => discoveryUpdateQueued = true;

        public void Update()
        {
            if (!Main.Multiplayer.NetworkManager.IsConnected && originalColors.Count > 0)
                RestoreCellColors();

            if (!mapUpdateQueued && !discoveryUpdateQueued)
                return;

            bool redraw = discoveryUpdateQueued;
            discoveryUpdateQueued = false;
            mapUpdateQueued = false;
            var widget = Object.FindObjectOfType<NewMapMenuWidget>();
            if (widget == null || (widget.ParentWidget?.IsActive() != true && Core.Logic?.IsPaused != true))
                return;

            if (redraw)
                RedrawDiscoveries(widget);

            RefreshMap(widget);
            mapUpdateQueued = false;
        }

        private static void RedrawDiscoveries(NewMapMenuWidget widget)
        {
            var map = Core.NewMapManager;
            if (map == null ||
                !(MapRenderers?.GetValue(widget) is List<MapRenderer> renderers) ||
                !renderers.Exists(renderer => renderer.Root != null && renderer.Root.gameObject.activeInHierarchy) ||
                !(WidgetCellsByKey?.GetValue(widget) is Dictionary<CellKey, CellData> cellsByKey) ||
                !(WidgetKeysByZone?.GetValue(widget) is Dictionary<ZoneKey, List<CellKey>> keysByZone) ||
                WidgetCells == null)
                return;

            // Refresh the existing renderers without reopening the widget, which would recenter the view.
            var cells = map.GetAllRevealedCells();
            int explored = 0;
            foreach (var cell in cells)
                if (!cell.IgnoredForMapPercentage)
                    explored++;

#if COOP_DEBUG_TOOLS
            if (DebugMapTeleport.Enabled && map.DEBUG_GetCurrentMap()?.Cells is List<CellData> allCells)
                cells = allCells;
#endif
            var secrets = map.GetAllRevealSecretsCells();
            var marks = map.GetAllMarks();
            var localCell = map.GetPlayerCell();
            WidgetCells.SetValue(widget, cells);
            cellsByKey.Clear();
            keysByZone.Clear();

            foreach (var cell in cells)
            {
                if (cellsByKey.ContainsKey(cell.CellKey))
                    continue;

                cellsByKey.Add(cell.CellKey, cell);
                if (!keysByZone.TryGetValue(cell.ZoneId, out var keys))
                {
                    keys = new List<CellKey>();
                    keysByZone.Add(cell.ZoneId, keys);
                }
                keys.Add(cell.CellKey);
            }

            int total = map.GetTotalCells();
            if (widget.PercentText != null)
                widget.PercentText.text = (total > 0 ? explored * 100 / total : 0) + "%";

            foreach (var renderer in renderers)
            {
                if (renderer.Root == null)
                    continue;

                var oldMarks = MapMarksRoot?.GetValue(renderer) as RectTransform;
                bool? marksVisible = oldMarks != null ? (bool?)oldMarks.gameObject.activeSelf : null;
                renderer.Render(cells, secrets, marks, localCell);
                if (marksVisible.HasValue)
                    renderer.SetVisibleMarks(marksVisible.Value);
            }
#if COOP_DEBUG_TOOLS
            DebugMapTeleport.RefreshSelection(widget, CurrentRenderer?.GetValue(widget) as MapRenderer);
#endif
        }

        internal void RestoreCellColors()
        {
            foreach (var entry in originalColors)
                if (entry.Key != null)
                {
                    RgbMapCellWipe.SetActive(entry.Key, false);
                    entry.Key.color = entry.Value;
                }
            originalColors.Clear();
        }

        internal void RefreshMap(NewMapMenuWidget widget)
        {
            RestoreCellColors();
            var multiplayer = Main.Multiplayer;
            if (!multiplayer.NetworkManager.IsConnected ||
                !(MapRenderers?.GetValue(widget) is List<MapRenderer> renderers))
                return;

            CellKey localCell = Core.NewMapManager?.GetPlayerCell();
            if (localCell != null && PlayerNameColors.Selected == Protocol.SupremeColorIndex)
                PaintCell(renderers, localCell, Protocol.SupremeColorIndex);

            if (!multiplayer.config.showPlayersOnMap)
                return;

            foreach (PlayerStatus player in multiplayer.OtherPlayerManager.AllConnectedPlayers)
            {
                if (player.Team != multiplayer.PlayerTeam && !multiplayer.config.showOtherTeamOnMap)
                    continue;

                CellKey cell = GetPlayerCell(player);
                if (cell == null || cell.Equals(localCell))
                    continue;

                PaintCell(renderers, cell, player.NameColor);
            }
        }

        internal void UpdateMapIndicators(NewMapMenuWidget widget, MapPlayerIndicatorDisplay display)
        {
            var multiplayer = Main.Multiplayer;
            if (widget == null || !widget.gameObject.activeInHierarchy || !display.IsMapVisible)
                return;
            if (multiplayer?.NetworkManager.IsConnected != true)
            {
                display.Trace("No connection");
                return;
            }
            if (!multiplayer.config.showPlayersOnMap || MapEnabled?.GetValue(widget) is false)
            {
                display.Trace(!multiplayer.config.showPlayersOnMap ? "Player display disabled" : "Native map disabled");
                return;
            }

            MapRenderer renderer = GetActiveMapRenderer(widget);
            if (renderer == null)
            {
                display.Trace("No active map renderer");
                return;
            }

            var canvas = renderer.Root.GetComponentInParent<Canvas>()?.rootCanvas;
            if (!(canvas?.transform is RectTransform canvasRect) || canvasRect.rect.width < 1f || canvasRect.rect.height < 1f)
            {
                display.Trace("Invalid map Canvas");
                return;
            }

            // The map and the indicator share the native canvas and its video scaling.
            Rect area = GetMapBounds(canvasRect, canvasRect);
            if (widget.transform is RectTransform widgetRect)
                area = Intersect(area, GetMapBounds(widgetRect, canvasRect));
            if (MapScrollRect?.GetValue(widget) is ScrollRect scrollRect && scrollRect.viewport != null &&
                renderer.Root.IsChildOf(scrollRect.viewport))
                area = Intersect(area, GetMapBounds(scrollRect.viewport, canvasRect));
            for (Transform parent = renderer.Root.parent; parent != null && parent != canvasRect; parent = parent.parent)
            {
                if (parent is RectTransform rect && (parent.GetComponent<RectMask2D>()?.isActiveAndEnabled == true ||
                    parent.GetComponent<Mask>()?.isActiveAndEnabled == true))
                    area = Intersect(area, GetMapBounds(rect, canvasRect));
            }
            if (area.width < 1f || area.height < 1f)
            {
                display.Trace("Map viewport outside Canvas");
                return;
            }
            ReadMapHud(widget, renderer.Root, area, canvasRect);

            float scale = canvasRect.rect.height * (0.8f / 720f);
            var images = RenderedCells?.GetValue(renderer) as Dictionary<CellKey, Image>;
#if COOP_DEBUG_TOOLS
            var summary = display.SampleDiagnostics() ? new System.Text.StringBuilder() : null;
            summary?.AppendFormat(CultureInfo.InvariantCulture, "Viewport {0:0}x{1:0} | ", area.width, area.height);
#endif
            foreach (var player in multiplayer.OtherPlayerManager.AllConnectedPlayers)
            {
                if (player.Team != multiplayer.PlayerTeam && !multiplayer.config.showOtherTeamOnMap)
                    continue;
#if COOP_DEBUG_TOOLS
                summary?.Append(player.Name).Append('=');
#endif
                CellKey cell = GetPlayerCell(player);
                Vector2 direction = Vector2.zero;
                Vector2? target = null;
                if (cell != null && HasCell(cell))
                {
                    Image image = null;
                    images?.TryGetValue(cell, out image);
                    Vector3 world = image != null
                        ? image.rectTransform.TransformPoint(image.rectTransform.rect.center)
                        : renderer.Root.TransformPoint(renderer.GetPosition(cell));
                    Vector2 point = ToMapPoint(canvasRect, world);
                    if (image != null && image.isActiveAndEnabled && !image.canvasRenderer.cull &&
                        area.Overlaps(GetMapBounds(image.rectTransform, canvasRect)) &&
                        !mapHud.Exists(hud => hud.Contains(point)))
                    {
#if COOP_DEBUG_TOOLS
                        summary?.Append("cell visible | ");
#endif
                        continue;
                    }
                    if (IsFinite(point.sqrMagnitude))
                    {
                        target = point;
                        direction = point - area.center;
                    }
                }
                if (!HasDirection(direction) &&
                    (!TryGetDirectionToPlayer(player, out direction) || !HasDirection(direction)))
                {
#if COOP_DEBUG_TOOLS
                    summary?.Append("no direction | ");
#endif
                    continue;
                }
                if (TryPlaceMapIndicator(direction, target, area, scale, out var center))
                {
                    Vector2 bearing = target.GetValueOrDefault() - center;
                    if (target.HasValue && HasDirection(bearing))
                        direction = bearing;
                    display.Show(canvasRect, center, direction, player.NameColor, scale);
#if COOP_DEBUG_TOOLS
                    summary?.Append("placed | ");
#endif
                }
#if COOP_DEBUG_TOOLS
                else
                    summary?.Append("viewport too small | ");
#endif
            }
#if COOP_DEBUG_TOOLS
            if (summary != null)
            {
                display.AppendRenderDiagnostics(summary);
                display.Trace(summary.ToString());
            }
#endif
        }

        private static bool HasDirection(Vector2 direction)
        {
            float lengthSquared = direction.sqrMagnitude;
            return lengthSquared >= 0.001f && IsFinite(lengthSquared);
        }

        private static bool IsFinite(float number) => !float.IsNaN(number) && !float.IsInfinity(number);

        private static MapRenderer GetActiveMapRenderer(NewMapMenuWidget widget)
        {
            var current = CurrentRenderer?.GetValue(widget) as MapRenderer;
            if (current?.Root != null && current.Root.gameObject.activeInHierarchy)
                return current;

            if (!(MapRenderers?.GetValue(widget) is List<MapRenderer> renderers))
                return null;

            foreach (var renderer in renderers)
                if (renderer?.Root != null && renderer.Root.gameObject.activeInHierarchy)
                    return renderer;

            return null;
        }

        private static readonly FieldInfo[] MapHudFields = System.Array.ConvertAll(new[]
        {
            "DistrictText", "ZoneText", "PercentText", "CherubsText", "MapControlsRootNormal",
            "MapControlsRootTeleport", "MapControlsNotMap", "selectMarkRoot", "MarkFrameImage",
            "noMapText", "zoomIconInput", "addMarkNormalButton", "addMarkDisableButton",
            "removeMarkButton", "teleportNormalButton", "teleportDisableButton"
        }, name => AccessTools.Field(typeof(NewMapMenuWidget), name));

        private readonly Vector3[] viewportCorners = new Vector3[4];
        private readonly List<Rect> mapHud = new();
        private readonly List<Graphic> hudGraphics = new();
        private readonly HashSet<Graphic> hudSeen = new();
        private NewMapMenuWidget hudWidget;
        private RectTransform hudMapRoot;
        private float nextHudScan;

        private void ReadMapHud(NewMapMenuWidget widget, RectTransform mapRoot, Rect area, RectTransform canvas)
        {
            if (hudWidget != widget || hudMapRoot != mapRoot || Time.unscaledTime >= nextHudScan)
            {
                hudWidget = widget;
                hudMapRoot = mapRoot;
                nextHudScan = Time.unscaledTime + 0.5f;
                hudGraphics.Clear();
                hudSeen.Clear();

                // The renderer owns the scrolling cells. The remaining widget branches are fixed UI.
                foreach (var graphic in widget.GetComponentsInChildren<Graphic>(true))
                    if (!graphic.transform.IsChildOf(mapRoot))
                        AddHudGraphic(graphic);
                foreach (var field in MapHudFields)
                {
                    object value = field?.GetValue(widget);
                    GameObject element = value as GameObject ?? (value as Component)?.gameObject;
                    if (element == null)
                        continue;
                    foreach (var graphic in element.GetComponentsInChildren<Graphic>(true))
                        AddHudGraphic(graphic);
                }
            }

            mapHud.Clear();
            foreach (var graphic in hudGraphics)
            {
                if (graphic == null || !graphic.isActiveAndEnabled || graphic.canvasRenderer.cull ||
                    graphic.color.a <= 0f || graphic.GetComponentInParent<CanvasGroup>()?.alpha <= 0.01f)
                    continue;
                var bounds = GetMapBounds(graphic.rectTransform, canvas);
                if (bounds.width >= area.width * 0.9f && bounds.height >= area.height * 0.9f)
                    continue;
                var clipped = Intersect(area, bounds);
                if (clipped.width > 0f && clipped.height > 0f)
                    mapHud.Add(clipped);
            }
        }

        private void AddHudGraphic(Graphic graphic)
        {
            if (hudSeen.Add(graphic))
                hudGraphics.Add(graphic);
        }

        private static Vector2 ToMapPoint(RectTransform canvas, Vector3 point)
        {
            Vector3 local = canvas.InverseTransformPoint(point);
            return new Vector2(local.x, -local.y);
        }

        private Rect GetMapBounds(RectTransform rect, RectTransform canvas)
        {
            rect.GetWorldCorners(viewportCorners);
            Vector2 min = ToMapPoint(canvas, viewportCorners[0]), max = min;
            for (int i = 1; i < viewportCorners.Length; i++)
            {
                Vector2 point = ToMapPoint(canvas, viewportCorners[i]);
                min = Vector2.Min(min, point);
                max = Vector2.Max(max, point);
            }
            return Rect.MinMaxRect(min.x, min.y, max.x, max.y);
        }

        private static Rect Intersect(Rect a, Rect b)
        {
            float x = Mathf.Max(a.xMin, b.xMin), y = Mathf.Max(a.yMin, b.yMin);
            return new Rect(x, y, Mathf.Max(0f, Mathf.Min(a.xMax, b.xMax) - x),
                Mathf.Max(0f, Mathf.Min(a.yMax, b.yMax) - y));
        }

        private bool TryPlaceMapIndicator(Vector2 direction, Vector2? target, Rect area, float scale, out Vector2 center)
        {
            center = Vector2.zero;
            float padding = MapPlayerIndicatorDisplay.EdgePadding(scale);
            var safe = Rect.MinMaxRect(area.xMin + padding, area.yMin + padding, area.xMax - padding, area.yMax - padding);
            if (safe.width <= 0f || safe.height <= 0f)
                return false;

            float reachSide = direction.x == 0f ? float.PositiveInfinity : safe.width * 0.5f / Mathf.Abs(direction.x);
            float reachTopOrBottom = direction.y == 0f ? float.PositiveInfinity : safe.height * 0.5f / Mathf.Abs(direction.y);
            bool horizontal = reachTopOrBottom < reachSide;
            float start = horizontal ? safe.xMin : safe.yMin;
            float end = horizontal ? safe.xMax : safe.yMax;
            float acrossMin = horizontal ? safe.yMin : safe.xMin;
            float acrossMax = horizontal ? safe.yMax : safe.xMax;
            float edge = (horizontal ? direction.y : direction.x) > 0f ? acrossMax : acrossMin;
            Vector2 point = target ?? (safe.center + direction * Mathf.Min(reachSide, reachTopOrBottom));
            float preferred = Mathf.Clamp(horizontal ? point.x : point.y, start, end);

            Vector2 At(float across, float along) => horizontal ? new Vector2(along, across) : new Vector2(across, along);

            Vector2 ideal = At(edge, preferred);
            float towardCenter = Mathf.Sign((acrossMin + acrossMax) * 0.5f - edge);
            float maxInset = (acrossMax - acrossMin) * 0.25f;
            float inner = edge + towardCenter * maxInset;

            bool hasEdgeGap = TryFindEdgeGap(horizontal, edge, start, end, preferred, padding, out float along);
            if (hasEdgeGap && along == preferred)
            {
                center = ideal;
                return true;
            }
            bool hasInsetGap = TryFindEdgeGap(!horizontal, preferred, Mathf.Min(edge, inner), Mathf.Max(edge, inner),
                edge, padding, out float insetEdge);
            if (hasInsetGap && (!hasEdgeGap || Mathf.Abs(insetEdge - edge) < Mathf.Abs(along - preferred)))
            {
                center = At(insetEdge, preferred);
                return true;
            }
            if (hasEdgeGap)
            {
                center = At(edge, along);
                return true;
            }

            // Try a combination if sliding or moving inward alone hits other HUD elements.
            for (int inset = 1; inset < 4; inset++)
            {
                float line = edge + towardCenter * Mathf.Min(maxInset, inset * padding);
                if (TryFindEdgeGap(horizontal, line, start, end, preferred, padding, out float spot))
                {
                    center = At(line, spot);
                    return true;
                }
            }
            center = ideal;
            return true;
        }

        private bool TryFindEdgeGap(bool horizontal, float edge, float start, float end, float preferred,
            float padding, out float spot)
        {
            float best = 0f;
            float distance = float.PositiveInfinity;
            Check(preferred);
            if (distance == 0f)
            {
                spot = best;
                return true;
            }

            foreach (var hud in mapHud)
            {
                float acrossMin = horizontal ? hud.yMin : hud.xMin;
                float acrossMax = horizontal ? hud.yMax : hud.xMax;
                if (edge + padding <= acrossMin || edge - padding >= acrossMax)
                    continue;
                Check((horizontal ? hud.xMin : hud.yMin) - padding - 0.5f);
                Check((horizontal ? hud.xMax : hud.yMax) + padding + 0.5f);
            }
            spot = best;
            return !float.IsPositiveInfinity(distance);

            void Check(float candidate)
            {
                candidate = Mathf.Clamp(candidate, start, end);
                float offset = Mathf.Abs(candidate - preferred);
                if (offset >= distance)
                    return;
                Vector2 center = horizontal ? new Vector2(candidate, edge) : new Vector2(edge, candidate);
                var icon = new Rect(center.x - padding, center.y - padding, padding * 2f, padding * 2f);
                if (mapHud.Exists(hud => hud.Overlaps(icon)))
                    return;
                distance = offset;
                best = candidate;
            }
        }

        private void PaintCell(List<MapRenderer> renderers, CellKey cell, byte color)
        {
            bool rgb = color == Protocol.SupremeColorIndex;
            foreach (var renderer in renderers)
            {
                if (!(RenderedCells?.GetValue(renderer) is Dictionary<CellKey, Image> images) ||
                    !images.TryGetValue(cell, out Image image) ||
                    image == null || originalColors.ContainsKey(image))
                    continue;

                originalColors.Add(image, image.color);
                if (rgb)
                    RgbMapCellWipe.SetActive(image, true);
                else
                    image.color = RgbMapCellWipe.Highlight(image.color, PlayerNameColors.Get(color));
            }
        }

    }

}
