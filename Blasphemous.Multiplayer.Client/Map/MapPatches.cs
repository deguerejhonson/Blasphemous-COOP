using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Client.Players;
using Blasphemous.Multiplayer.Common;
using System.Collections.Generic;
using Blasphemous.Multiplayer.Client.ProgressSync;
using Framework.Managers;
using Framework.Map;
using Gameplay.UI.Others.MenuLogic;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace Blasphemous.Multiplayer.Client.Map
{
    // Show other players on map screen
    [HarmonyPatch(typeof(NewMapMenuWidget), "OnShow")]
    class MapMenuWidget_Patch
    {
        public static void Postfix(NewMapMenuWidget __instance)
        {
            var multiplayer = Main.Multiplayer;
            if (multiplayer == null)
                return;

            var display = __instance.GetComponent<MapPlayerIndicatorDisplay>();
            if (display == null)
                display = __instance.gameObject.AddComponent<MapPlayerIndicatorDisplay>();
            display.SetMapVisible(true);

            try
            {
#if COOP_DEBUG_TOOLS
                multiplayer.MapManager.QueueDiscoveryUpdate();
#endif
                multiplayer.MapManager.RefreshMap(__instance);
                PersonalCherubSync.RefreshMapCounter(__instance);
            }
            catch (System.Exception exception)
            {
                ModLog.Warn("[CoopDiag][MapArrow] Map refresh failed on open. " + exception);
            }
        }
    }

    [HarmonyPatch]
    internal static class MapIndicatorHidePatch
    {
        private static System.Collections.Generic.IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(BasicUIBlockingWidget), "FadeHide");
            yield return AccessTools.Method(typeof(BasicUIBlockingWidget), "Deactivate");
        }

        private static void Prefix(BasicUIBlockingWidget __instance)
        {
            foreach (var widget in Resources.FindObjectsOfTypeAll<NewMapMenuWidget>())
                if (widget != null && widget.ParentWidget == __instance)
                    widget.GetComponent<MapPlayerIndicatorDisplay>()?.SetMapVisible(false);
        }
    }

    internal sealed class MapPlayerIndicatorDisplay : MonoBehaviour
    {
        private const float StandardPortraitSize = 33f;
        private const float IndicatorScale = 0.9f;
        private const float PortraitSize = StandardPortraitSize * IndicatorScale;
        private const float ArrowOffset = PortraitSize * 0.5f + StandardPortraitSize * 0.15f * IndicatorScale;
        private static readonly Vector2 ArrowSize = new(5f * IndicatorScale, 10f * IndicatorScale);

        private sealed class Indicator
        {
            internal RawImage Portrait;
            internal RawImage Arrow;
        }

        private readonly List<Indicator> indicators = new();
        private NewMapMenuWidget widget;
        private RectTransform layer;
        private Canvas overlayCanvas;
        private Camera presentationCamera;
        private Texture2D arrowTexture;
        private int visible;
        private bool mapVisible;
#if COOP_DEBUG_TOOLS
        private float nextDiagnosticAt;
        private string lastDiagnostic;
#endif

        private void Awake() => widget = GetComponent<NewMapMenuWidget>();

        internal bool IsMapVisible => mapVisible;

        internal void SetMapVisible(bool value)
        {
            if (mapVisible != value)
                Trace(value ? "Map opened" : "Map closed");
            mapVisible = value;
#if COOP_DEBUG_TOOLS
            nextDiagnosticAt = 0f;
#endif
            if (!value)
                HideIndicators();
        }

        [System.Diagnostics.Conditional("COOP_DEBUG_TOOLS")]
        internal void Trace(string message)
        {
#if COOP_DEBUG_TOOLS
            if (lastDiagnostic == message)
                return;
            lastDiagnostic = message;
            ModLog.Info("[CoopDiag][MapArrow] " + message);
#endif
        }

#if COOP_DEBUG_TOOLS
        internal bool SampleDiagnostics()
        {
            float now = Time.unscaledTime;
            if (now < nextDiagnosticAt)
                return false;
            nextDiagnosticAt = now + 0.5f;
            return true;
        }

        internal void AppendRenderDiagnostics(System.Text.StringBuilder summary)
        {
            if (visible == 0 || overlayCanvas == null)
                return;

            var indicator = indicators[0];
            var rootCanvas = overlayCanvas.rootCanvas;
            int layerId = layer.gameObject.layer;
            summary.Append("layers=").Append(layerId).Append('/').Append(indicator.Portrait.gameObject.layer)
                .Append('/').Append(indicator.Arrow.gameObject.layer).Append(" order=").Append(overlayCanvas.sortingOrder);
            if (rootCanvas != null)
            {
                Rect pixelRect = rootCanvas.pixelRect;
                Rect displayed = RectTransformUtility.PixelAdjustRect(indicator.Portrait.rectTransform, rootCanvas);
                var texture = indicator.Portrait.texture as Texture2D;
                summary.Append(" render=").Append(rootCanvas.renderMode)
                    .Append(" canvasPx=").Append(pixelRect.width).Append('x').Append(pixelRect.height)
                    .Append(" scale=").Append(rootCanvas.scaleFactor)
                    .Append(" iconPx~=").Append(displayed.width * rootCanvas.scaleFactor).Append('x')
                    .Append(displayed.height * rootCanvas.scaleFactor)
                    .Append(" texture=").Append(texture != null ? texture.width + "x" + texture.height : "none")
                    .Append(" mips=").Append(texture != null ? texture.mipmapCount : 0);
            }
            var camera = rootCanvas?.worldCamera;
            if (camera != null)
            {
                summary.Append(" camera=").Append(camera.name).Append(" cameraPx=")
                    .Append(camera.pixelWidth).Append('x').Append(camera.pixelHeight)
                    .Append(" mask=0x").Append(camera.cullingMask.ToString("X8"));
                if (camera.targetTexture != null)
                    summary.Append(" targetPx=").Append(camera.targetTexture.width).Append('x').Append(camera.targetTexture.height);
            }
        }
#endif

        private void LateUpdate()
        {
            if (!mapVisible)
            {
                HideIndicators();
                return;
            }

            visible = 0;
            Main.Multiplayer?.MapManager.UpdateMapIndicators(widget, this);
            if (visible == 0)
            {
                HideIndicators();
                return;
            }
            for (int i = 0; i < indicators.Count; i++)
                if (indicators[i].Portrait != null)
                    indicators[i].Portrait.gameObject.SetActive(i < visible);
        }

        internal static float EdgePadding(float scale)
        {
            float arrowTip = ArrowOffset + ArrowSize.x * 0.5f;
            float arrowHalfHeight = ArrowSize.y * 0.5f;
            return (Mathf.Sqrt(arrowTip * arrowTip + arrowHalfHeight * arrowHalfHeight) + 3f) * scale;
        }

        internal void Show(RectTransform canvas, Vector2 center, Vector2 direction, byte color, float scale)
        {
            Vector3 local = new(center.x, -center.y, 0f);
            if (!TryProject(canvas, local, out Vector2 point, out float pixelsPerUnit))
                return;

            if (layer == null)
            {
                indicators.Clear();
                var layerObject = new GameObject("Co-op map indicators", typeof(RectTransform), typeof(Canvas));
                layer = layerObject.GetComponent<RectTransform>();
                overlayCanvas = layerObject.GetComponent<Canvas>();
                overlayCanvas.renderMode = RenderMode.ScreenSpaceOverlay;
                overlayCanvas.sortingOrder = short.MaxValue;
            }
            layer.gameObject.SetActive(true);
            scale *= pixelsPerUnit;
            if (visible == indicators.Count)
            {
                var portrait = CreateImage("Player portrait", layer);
                var arrow = CreateImage("Direction", portrait.transform);
                if (arrowTexture == null)
                    arrowTexture = CreateArrowTexture();
                arrow.texture = arrowTexture;
                indicators.Add(new Indicator { Portrait = portrait, Arrow = arrow });
            }

            var indicator = indicators[visible++];
            var icon = indicator.Portrait;
            icon.rectTransform.position = point;
            float size = PortraitSize * scale;
            icon.rectTransform.sizeDelta = new Vector2(size, size);
            bool rainbow = color == Protocol.SupremeColorIndex;
            if (rainbow && PenitentHudIcon.TryGetMapSupremeFrame(out Texture2D atlas, out Rect uv))
            {
                icon.texture = atlas;
                icon.uvRect = uv;
                icon.rectTransform.sizeDelta = new Vector2(size * 198f / 217f, size);
            }
            else
            {
                icon.texture = PenitentHudIcon.GetMapPortrait(color);
                icon.uvRect = new Rect(0f, 0f, 1f, 1f);
            }

            var pointer = indicator.Arrow;
            var bearing = new Vector2(direction.x, -direction.y).normalized;
            pointer.rectTransform.localPosition = bearing * (ArrowOffset * scale);
            pointer.rectTransform.localRotation = Quaternion.Euler(0f, 0f, Mathf.Atan2(bearing.y, bearing.x) * Mathf.Rad2Deg);
            pointer.rectTransform.sizeDelta = ArrowSize * scale;
            pointer.color = rainbow ? SupremeRgbEffect.Sample(SupremeRgbEffect.Phase) : PlayerNameColors.Get(color);
        }

        private bool TryProject(RectTransform canvas, Vector3 local, out Vector2 point, out float pixelsPerUnit)
        {
            point = default;
            pixelsPerUnit = 0f;
            var root = canvas.GetComponentInParent<Canvas>()?.rootCanvas;
            var uiCamera = root != null && root.renderMode != RenderMode.ScreenSpaceOverlay ? root.worldCamera : null;
            Vector3 world = canvas.TransformPoint(local);
            Vector3 right = canvas.TransformPoint(local + Vector3.right);
            if (uiCamera == null || uiCamera.targetTexture == null)
            {
                point = RectTransformUtility.WorldToScreenPoint(uiCamera, world);
                pixelsPerUnit = Vector2.Distance(point, RectTransformUtility.WorldToScreenPoint(uiCamera, right));
                return pixelsPerUnit > 0f;
            }

            var quad = Core.Logic?.CameraManager?.uiQuadRenderer;
            var mesh = quad != null ? quad.GetComponent<MeshFilter>()?.sharedMesh : null;
            if (presentationCamera == null)
                presentationCamera = GameObject.FindWithTag("VirtualCamera")?.GetComponent<Camera>();
            if (mesh == null || presentationCamera == null)
                return false;

            point = ProjectQuad(uiCamera.WorldToViewportPoint(world), quad.transform, mesh.bounds);
            pixelsPerUnit = Vector2.Distance(point,
                ProjectQuad(uiCamera.WorldToViewportPoint(right), quad.transform, mesh.bounds));
            return pixelsPerUnit > 0f;
        }

        private Vector2 ProjectQuad(Vector3 uv, Transform quad, Bounds bounds)
        {
            var local = bounds.center;
            local.x = Mathf.LerpUnclamped(bounds.min.x, bounds.max.x, uv.x);
            local.y = Mathf.LerpUnclamped(bounds.min.y, bounds.max.y, uv.y);
            return presentationCamera.WorldToScreenPoint(quad.TransformPoint(local));
        }

        private static RawImage CreateImage(string name, Transform parent)
        {
            var imageObject = new GameObject(name, typeof(RectTransform), typeof(RawImage)) { layer = parent.gameObject.layer };
            var image = imageObject.GetComponent<RawImage>();
            image.rectTransform.SetParent(parent, false);
            image.rectTransform.anchorMin = new Vector2(0.5f, 0.5f);
            image.rectTransform.anchorMax = new Vector2(0.5f, 0.5f);
            image.rectTransform.pivot = new Vector2(0.5f, 0.5f);
            image.raycastTarget = false;
            return image;
        }

        private static Texture2D CreateArrowTexture()
        {
            const int logicalWidth = 5;
            const int logicalHeight = 9;
            const int supersample = 10;
            int width = logicalWidth * supersample;
            int height = logicalHeight * supersample;
            var texture = new Texture2D(width, height, TextureFormat.RGBA32, true);
            var pixels = new Color32[width * height];
            var edge = new Color32(77, 70, 65, 255);
            for (int x = 0; x < width; x++)
            {
                int logicalX = x / supersample;
                int halfHeight = (logicalHeight / 2) - logicalX;
                for (int y = 0; y < height; y++)
                {
                    int logicalY = y / supersample - logicalHeight / 2;
                    if (Mathf.Abs(logicalY) <= halfHeight)
                        pixels[y * width + x] = logicalX == 0 || Mathf.Abs(logicalY) == halfHeight
                            ? edge : (Color32)Color.white;
                }
            }
            texture.SetPixels32(pixels);
            // Filter the supersampled arrow when it rotates on the screen.
            texture.filterMode = FilterMode.Trilinear;
            texture.wrapMode = TextureWrapMode.Clamp;
            texture.Apply(true, true);
            return texture;
        }

        private void OnDisable() => SetMapVisible(false);

        private void HideIndicators()
        {
            visible = 0;
            if (layer != null)
                layer.gameObject.SetActive(false);
            foreach (var indicator in indicators)
                if (indicator.Portrait != null)
                    indicator.Portrait.gameObject.SetActive(false);
        }

        private void OnDestroy()
        {
            if (layer != null)
                Destroy(layer.gameObject);
            if (arrowTexture != null)
                Destroy(arrowTexture);
        }
    }

    // Remove confessor icons from map once beaten
    [HarmonyPatch(typeof(NewMapManager), "GetAllMarks")]
    class MapManagerConfessor_Patch
    {
        public static void Prefix(NewMapManager __instance, MapData ___CurrentMap)
        {
            if (Core.Events.GetFlag("CONFESSOR_1_ARENACOMPLETED")) RemoveConfessorMarker(new Vector2(-100, -13));
            if (Core.Events.GetFlag("CONFESSOR_2_ARENACOMPLETED")) RemoveConfessorMarker(new Vector2(-480, 96));
            if (Core.Events.GetFlag("CONFESSOR_3_ARENACOMPLETED")) RemoveConfessorMarker(new Vector2(-660, -170));
            if (Core.Events.GetFlag("CONFESSOR_4_ARENACOMPLETED")) RemoveConfessorMarker(new Vector2(-880, -4));
            if (Core.Events.GetFlag("CONFESSOR_5_ARENACOMPLETED")) RemoveConfessorMarker(new Vector2(260, 42));
            if (Core.Events.GetFlag("CONFESSOR_6_ARENACOMPLETED")) RemoveConfessorMarker(new Vector2(280, 10));
            if (Core.Events.GetFlag("CONFESSOR_7_ARENACOMPLETED")) RemoveConfessorMarker(new Vector2(0, 120));

            void RemoveConfessorMarker(Vector2 position)
            {
                CellKey cellKey = __instance.GetCellKeyFromPosition(position);
                if (___CurrentMap.CellsByCellKey.ContainsKey(cellKey))
                {
                    ___CurrentMap.CellsByCellKey[cellKey].Type = EditorMapCellData.CellType.Normal;
                }
            }
        }
    }
}
