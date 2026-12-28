using Blasphemous.Multiplayer.Common;
using Blasphemous.Multiplayer.Client.Players;
using Framework.Managers;
using Gameplay.GameControllers.Penitent.Effects;
using Framework.Map;
using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Tools.Level.Interactables;
using UnityEngine;
using UnityEngine.UI;
using GuiltConfigData = Tools.DataContainer.GuiltConfigData;
using Object = UnityEngine.Object;

namespace Blasphemous.Multiplayer.Client.Map;

[HarmonyPatch]
internal static class GuiltSync
{
    internal const string EffectPrefix = "coop/guilt-fx/";
    private static readonly List<GameObject> Effects = new();
    private static readonly List<GuiltManager.GuiltDrop> PersonalAppearances = new();
    private static readonly Dictionary<GuiltManager.GuiltDrop, GameObject> PersonalDeathVisuals = new();

    private sealed class OwnerFragments
    {
        internal byte Color;
        internal bool HasSnapshot;
        internal GuiltFragmentState[] Fragments;
        internal readonly Dictionary<Vector3, GameObject> Visuals = new();
        internal readonly Dictionary<Vector3, float> Hidden = new();
        internal readonly Dictionary<Vector3, GuiltOneShot> Appearing = new();
    }

    private static readonly Dictionary<string, OwnerFragments> Remote = new();
    private static readonly AccessTools.FieldRef<GuiltManager, GuiltConfigData> Config =
        AccessTools.FieldRefAccess<GuiltManager, GuiltConfigData>("guiltConfig");
    private static readonly AccessTools.FieldRef<InteractableGuiltDrop, string> NativeDropId =
        AccessTools.FieldRefAccess<InteractableGuiltDrop, string>("dropId");
    private static byte[] _lastSent;
    private static float _nextUpdate;
    private static bool _roomChanged;
    private static string _visualRoom;

    internal static bool Active => Main.Multiplayer?.NetworkManager?.IsConnected == true &&
        Main.Multiplayer.SteamSessionManager?.IsInLobby == true;

    internal static void Reset()
    {
        RoomUnloaded();
        Remote.Clear();
        PersonalAppearances.Clear();
        GuiltSpritePalette.Clear();
        _lastSent = null;
        Main.Multiplayer.MapManager.QueueDiscoveryUpdate();
    }

    internal static void RoomUnloaded()
    {
        foreach (var owner in Remote.Values)
            ClearVisuals(owner);
        foreach (var visual in PersonalDeathVisuals.Values)
            if (visual != null)
                Object.Destroy(visual);
        PersonalDeathVisuals.Clear();
        foreach (var effect in Effects)
            if (effect != null)
                Object.Destroy(effect);
        Effects.Clear();
        _visualRoom = null;
        _roomChanged = true;
        _nextUpdate = 0f;
    }

    internal static void Update()
    {
        if (!Active || !Main.Multiplayer.CurrentlyInLevel ||
            Core.LevelManager?.InsideChangeLevel != false || Core.GuiltManager == null)
            return;
        string room = Core.LevelManager.currentLevel?.LevelName;
        foreach (var owner in Remote.Values)
            if (owner.Appearing.Any(entry => entry.Value == null))
                RebuildVisuals(owner);
        if (Time.unscaledTime < _nextUpdate)
            return;
        _nextUpdate = Time.unscaledTime + 0.25f;
        var drops = Core.GuiltManager.GetAllDrops();
        PersonalAppearances.RemoveAll(drop => !drops.Contains(drop) ||
            (drop.scene == room && PlayEffect(drop.position, PlayerNameColors.Selected, true, false,
                onComplete: () => ShowPersonalDeathVisual(drop)) != null));
        var fragments = drops
            .Where(drop => drop != null && !drop.isLinked && !string.IsNullOrEmpty(drop.scene) &&
                drop.scene.Length <= GuiltFragmentState.MaxRoomLength)
            .Take(byte.MaxValue)
            .Select(drop => new GuiltFragmentState(drop.scene)
            {
                X = drop.position.x, Y = drop.position.y, Z = drop.position.z,
                CellX = drop.cellKey?.X ?? int.MinValue, CellY = drop.cellKey?.Y ?? int.MinValue
            }).ToArray();
        byte[] state = GuiltFragmentState.Encode(PlayerNameColors.Selected, fragments);
        if (_lastSent == null || !_lastSent.SequenceEqual(state))
        {
            _lastSent = state;
            Main.Multiplayer.NetworkManager.SendGuiltFragments(state);
            Main.Multiplayer.MapManager.QueueDiscoveryUpdate();
        }

        foreach (var owner in Remote.Values)
            if (_roomChanged || owner.Hidden.Count > 0)
                RebuildVisuals(owner);
        _roomChanged = false;
        _visualRoom = room;
        Effects.RemoveAll(effect => effect == null);

        var nativeDrops = Object.FindObjectsOfType<InteractableGuiltDrop>();
        foreach (var entry in PersonalDeathVisuals.ToArray())
            if (Core.Logic?.Penitent?.Dead != true || entry.Key.scene != room || entry.Key.isLinked ||
                !drops.Contains(entry.Key) || HasNativeDrop(entry.Key, nativeDrops))
            {
                if (entry.Value != null)
                    Object.Destroy(entry.Value);
                PersonalDeathVisuals.Remove(entry.Key);
            }
        foreach (var drop in nativeDrops)
            if (drop.GetComponent<GuiltFragmentTint>() == null)
                drop.gameObject.AddComponent<GuiltFragmentTint>().Initialize(PlayerNameColors.Selected, true);
    }

    private static void ShowPersonalDeathVisual(GuiltManager.GuiltDrop drop)
    {
        var guilt = Core.GuiltManager;
        if (!Active || !Main.Multiplayer.CurrentlyInLevel || Core.LevelManager?.InsideChangeLevel != false ||
            Core.Logic?.Penitent?.Dead != true || guilt == null || drop.isLinked ||
            drop.scene != Core.LevelManager.currentLevel?.LevelName || !guilt.GetAllDrops().Contains(drop) ||
            PersonalDeathVisuals.ContainsKey(drop) || HasNativeDrop(drop, Object.FindObjectsOfType<InteractableGuiltDrop>()))
            return;

        // A death records the drop before the game can instantiate it on room load.
        var prefab = Config(guilt)?.dropPrefab;
        if (prefab != null)
            PersonalDeathVisuals.Add(drop, CreateIdleVisual(prefab, drop.position, PlayerNameColors.Selected,
                personal: true, bridgeFromVanish: true));
    }

    private static bool HasNativeDrop(GuiltManager.GuiltDrop drop, InteractableGuiltDrop[] nativeDrops) =>
        nativeDrops.Any(native => native != null && NativeDropId(native) == drop.id);

    internal static void Receive(string name, byte[] data, int offset)
    {
        if (!Active || string.IsNullOrEmpty(name) || name == Main.Multiplayer.PlayerName)
            return;
        var owner = GetOwner(name, data[offset]);
        var fragments = GuiltFragmentState.Decode(data, offset);
        string room = Core.LevelManager?.currentLevel?.LevelName;
        if (owner.HasSnapshot && room != null && room == _visualRoom && Main.Multiplayer.CurrentlyInLevel &&
            Core.LevelManager.InsideChangeLevel == false)
        {
            foreach (var fragment in fragments)
            {
                if (fragment.Room != room || !IsFinite(fragment.X) || !IsFinite(fragment.Y) || !IsFinite(fragment.Z))
                    continue;
                var point = new Vector3(fragment.X, fragment.Y, fragment.Z);
                if (owner.Hidden.ContainsKey(point) || owner.Appearing.ContainsKey(point) || owner.Fragments.Any(old =>
                    old.Room == room && old.X == point.x && old.Y == point.y && old.Z == point.z))
                    continue;
                StartRemoteAppearance(owner, point);
            }
        }
        owner.HasSnapshot = true;
        owner.Fragments = fragments;
        _roomChanged = true;
        Main.Multiplayer.MapManager.QueueDiscoveryUpdate();
    }

    private static OwnerFragments GetOwner(string name, byte color)
    {
        if (!Remote.TryGetValue(name, out var owner))
            Remote.Add(name, owner = new OwnerFragments { Fragments = new GuiltFragmentState[0] });
        if (owner.Color != color)
        {
            ClearVisuals(owner);
            owner.Color = color;
        }
        return owner;
    }

    private static void ClearVisuals(OwnerFragments owner)
    {
        foreach (var visual in owner.Visuals.Values)
            if (visual != null)
                Object.Destroy(visual);
        owner.Visuals.Clear();
        owner.Hidden.Clear();
        foreach (var effect in owner.Appearing.Values)
            if (effect != null)
                Object.Destroy(effect.gameObject);
        owner.Appearing.Clear();
    }

    private static void RebuildVisuals(OwnerFragments owner, Vector3? finishedAppearance = null)
    {
        if (!Main.Multiplayer.CurrentlyInLevel || Core.LevelManager?.InsideChangeLevel != false ||
            Core.GuiltManager == null)
            return;
        string room = Core.LevelManager.currentLevel?.LevelName;
        var prefab = Config(Core.GuiltManager)?.dropPrefab;
        if (prefab == null)
            return;

        foreach (var entry in owner.Hidden.ToArray())
            if (Time.unscaledTime >= entry.Value)
                owner.Hidden.Remove(entry.Key);
        foreach (var entry in owner.Appearing.ToArray())
            if (entry.Value == null)
                owner.Appearing.Remove(entry.Key);

        var points = new HashSet<Vector3>();
        foreach (var fragment in owner.Fragments)
            if (fragment.Room == room && IsFinite(fragment.X) && IsFinite(fragment.Y) && IsFinite(fragment.Z))
                points.Add(new Vector3(fragment.X, fragment.Y, fragment.Z));

        foreach (var entry in owner.Visuals.ToArray())
            if ((!points.Contains(entry.Key) || owner.Hidden.ContainsKey(entry.Key) || owner.Appearing.ContainsKey(entry.Key)) &&
                owner.Visuals.Remove(entry.Key))
                Object.Destroy(entry.Value);

        foreach (var point in points)
        {
            if (owner.Visuals.ContainsKey(point) || owner.Hidden.ContainsKey(point) || owner.Appearing.ContainsKey(point))
                continue;
            bool bridgeFromVanish = finishedAppearance.HasValue && point.Equals(finishedAppearance.Value);
            owner.Visuals.Add(point, CreateIdleVisual(prefab, point, owner.Color, bridgeFromVanish: bridgeFromVanish));
        }
    }

    private static GameObject CreateIdleVisual(GameObject prefab, Vector3 point, byte color, bool personal = false,
        bool bridgeFromVanish = false)
    {
        var root = new GameObject("Co-op Guilt Fragment");
        root.SetActive(false);
        root.transform.position = point;
        var visual = Object.Instantiate(prefab, point, Quaternion.identity, root.transform);
        foreach (var script in visual.GetComponentsInChildren<MonoBehaviour>(true))
            if (script != null)
                Object.DestroyImmediate(script);
        foreach (var collider in visual.GetComponentsInChildren<Collider2D>(true))
            collider.enabled = false;
        foreach (var body in visual.GetComponentsInChildren<Rigidbody2D>(true))
            body.simulated = false;
        visual.SetActive(true);
        root.SetActive(true);
        // The Animator may write the prefab's initial sprite when it becomes active.
        visual.AddComponent<GuiltFragmentTint>().Initialize(color, personal, bridgeFromVanish);
        return root;
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(InteractableGuiltDrop), "SetDropId")]
    private static void TintNewNativeDrop(InteractableGuiltDrop __instance)
    {
        if (Active && __instance.GetComponent<GuiltFragmentTint>() == null)
            __instance.gameObject.AddComponent<GuiltFragmentTint>().Initialize(PlayerNameColors.Selected, true);
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(GuiltManager), "AddDrop")]
    private static void OnDropCreated(GuiltManager.GuiltDrop __result)
    {
        if (!Active || __result == null || __result.isLinked)
            return;
        PersonalAppearances.Add(__result);
        if (__result.scene == Core.LevelManager?.currentLevel?.LevelName)
            SendEffect(true, __result.position, Vector3.zero);
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(GuiltManager), nameof(GuiltManager.OnDropTaken))]
    private static void OnDropTaken(GuiltManager __instance, string __0)
    {
        var player = Core.Logic?.Penitent;
        if (!Active || player == null || player.Dead)
            return;
        var drop = __instance.GetAllDrops().FirstOrDefault(item => item != null && item.id == __0 && !item.isLinked);
        if (drop != null && drop.scene == Core.LevelManager?.currentLevel?.LevelName)
            SendEffect(false, drop.position, player.transform.position);
    }

    private static void SendEffect(bool appear, Vector3 point, Vector3 player)
    {
        Main.Multiplayer.NetworkManager.SendPlayerAudio(EffectPrefix + string.Format(CultureInfo.InvariantCulture,
            "{0}/{1}/{2:R}/{3:R}/{4:R}/{5:R}/{6:R}/{7:R}", appear ? 1 : 0, PlayerNameColors.Selected,
            point.x, point.y, point.z, player.x, player.y, player.z));
    }

    internal static void ReceiveEffect(string playerName, string message)
    {
        if (!Active || !Main.Multiplayer.CurrentlyInLevel || Core.LevelManager?.InsideChangeLevel != false || Core.GuiltManager == null)
            return;
        string[] fields = message.Substring(EffectPrefix.Length).Split('/');
        if (fields.Length != 8 || (fields[0] != "0" && fields[0] != "1") || !byte.TryParse(fields[1], out byte color))
            return;
        var position = new float[6];
        for (int i = 0; i < position.Length; i++)
            if (!InteractableSoundSync.TryNumber(fields[i + 2], out position[i]))
                return;

        bool appear = fields[0] == "1";
        var point = new Vector3(position[0], position[1], position[2]);
        var player = new Vector3(position[3], position[4], position[5]);
        var owner = GetOwner(playerName, color);
        if (appear)
        {
            StartRemoteAppearance(owner, point);
            return;
        }
        if (owner.Appearing.TryGetValue(point, out var appearance))
        {
            if (appearance != null)
                Object.Destroy(appearance.gameObject);
            owner.Appearing.Remove(point);
        }
        PlayEffect(point, color, false, false);
        owner.Hidden[point] = Time.unscaledTime + 0.85f;
        if (owner.Visuals.TryGetValue(point, out var visual))
        {
            owner.Visuals.Remove(point);
            Object.Destroy(visual);
        }

        PlayEffect(player, color, false, true, Main.Multiplayer.OtherPlayerManager.FindActivePlayer(playerName));
        var prefab = Config(Core.GuiltManager)?.dropPrefab;
        var drop = prefab != null ? prefab.GetComponentInChildren<GuiltDropCollectibleItem>(true) : null;
        var pickup = Core.Logic?.Penitent?.GetComponentInChildren<GuiltDropRecover>(true);
        PlayNativeAudio(drop?.VanishingGuiltFx, point);
        PlayNativeAudio(pickup?.EnergyBlastFx, player);
    }

    private static void StartRemoteAppearance(OwnerFragments owner, Vector3 point)
    {
        if (owner.Hidden.ContainsKey(point) || owner.Appearing.ContainsKey(point))
            return;

        GuiltOneShot effect = null;
        effect = PlayEffect(point, owner.Color, true, false, onComplete: () =>
        {
            if (!owner.Appearing.TryGetValue(point, out var current) || !ReferenceEquals(current, effect))
                return;
            owner.Appearing.Remove(point);
            RebuildVisuals(owner, point);
        });
        if (effect != null)
            owner.Appearing[point] = effect;
    }

    internal static void PlayNativeAudio(string key, Vector3 point, bool visible = false)
    {
        if (string.IsNullOrEmpty(key) || Core.Audio == null || (!visible && !IsInView(point, point)))
            return;
        var sound = key.StartsWith("event:/", System.StringComparison.OrdinalIgnoreCase)
            ? Core.Audio.CreateEvent(key, point) : Core.Audio.CreateCatalogEvent(key, point);
        if (sound.isValid())
        {
            sound.setParameterValue("Panning", FMODAudioManager.GetPanningValueByPosition(point));
            sound.start();
            sound.release();
        }
    }

    internal static bool IsInView(Vector3 min, Vector3 max)
    {
        var camera = Camera.main;
        if (camera == null || Core.UI?.Fade?.IsActive == true || Core.LevelManager?.InsideChangeLevel != false)
            return false;
        var a = camera.WorldToViewportPoint(min);
        var b = camera.WorldToViewportPoint(max);
        return Mathf.Max(a.z, b.z) > 0f && Mathf.Max(a.x, b.x) >= 0f && Mathf.Min(a.x, b.x) <= 1f &&
            Mathf.Max(a.y, b.y) >= 0f && Mathf.Min(a.y, b.y) <= 1f;
    }

    private static GuiltOneShot PlayEffect(Vector3 point, byte color, bool reverse, bool pickup,
        OtherPlayerScript player = null, Action onComplete = null)
    {
        if (Core.GuiltManager == null)
            return null;
        var drop = Config(Core.GuiltManager)?.dropPrefab;
        var recovery = Core.Logic?.Penitent?.GetComponentInChildren<GuiltDropRecover>(true);
        GameObject prefab = pickup ? recovery?.GuiltDropRecoverEffect : drop;
        if (prefab == null)
            return null;
        var template = prefab.GetComponentInChildren<SpriteRenderer>(true);
        if (template == null)
            return null;

        float duration = pickup ? 23f / 24f :
            prefab.GetComponentInChildren<GuiltDropCollectibleItem>(true)?.VanishAnimDuration ?? 8f / 24f;
        if (duration <= 0f)
            duration = 8f / 24f;
        var visual = new GameObject("Co-op Guilt Effect");
        visual.transform.position = point;
        if (player != null)
        {
            visual.transform.SetParent(player.transform, false);
            visual.transform.localPosition = Vector3.zero;
        }
        var renderer = visual.AddComponent<SpriteRenderer>();
        renderer.sharedMaterial = template.sharedMaterial;
        renderer.sortingLayerID = template.sortingLayerID;
        renderer.sortingOrder = template.sortingOrder + 1;
        string appearanceSound = reverse
            ? drop?.GetComponentInChildren<GuiltDropCollectibleItem>(true)?.VanishingGuiltFx : null;
        var effect = visual.AddComponent<GuiltOneShot>();
        if (!effect.Initialize(renderer, template.sprite, color, duration, pickup, reverse, appearanceSound, onComplete))
        {
            Object.Destroy(visual);
            return null;
        }
        Effects.Add(visual);
        return effect;
    }

    private static bool IsFinite(float value) => !float.IsInfinity(value) && !float.IsNaN(value);

    [HarmonyPostfix]
    [HarmonyPatch(typeof(NewMapManager), nameof(NewMapManager.GetAllMarks))]
    private static void ReplaceDefaultGuiltMarkers(Dictionary<CellKey, List<MapData.MarkType>> __result)
    {
        if (Active && __result != null)
            foreach (var marks in __result.Values)
                marks.RemoveAll(mark => mark == MapData.MarkType.Guilt);
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(MapRenderer), nameof(MapRenderer.UpdateMarks))]
    private static void DrawMapMarkers(MapRenderer __instance, RectTransform ___markRoot)
    {
        if (!Active || Core.GuiltManager == null || ___markRoot == null ||
            __instance.Config?.Marks == null || !__instance.Config.Marks.TryGetValue(MapData.MarkType.Guilt, out var sprite) ||
            sprite == null)
            return;

        var stacks = new Dictionary<CellKey, List<byte>>();
        foreach (var drop in Core.GuiltManager.GetAllCurrentMapDrops())
            if (drop?.cellKey != null && !drop.isLinked)
                AddMarker(stacks, drop.cellKey, PlayerNameColors.Selected);
        foreach (var owner in Remote.Values)
            foreach (var fragment in owner.Fragments)
                if (fragment.CellX != int.MinValue && fragment.CellY != int.MinValue)
                {
                    var key = new CellKey(fragment.CellX, fragment.CellY);
                    if (MapManager.HasCell(key))
                        AddMarker(stacks, key, owner.Color);
                }

        foreach (var stack in stacks)
        {
            Vector2 position = __instance.GetPosition(stack.Key);
            float width = sprite.rect.width;
            for (int i = 0; i < stack.Value.Count; i++)
            {
                var marker = new GameObject("Co-op Guilt Marker", typeof(RectTransform), typeof(Image));
                var rect = marker.GetComponent<RectTransform>();
                rect.SetParent(___markRoot, false);
                rect.localPosition = position + Vector2.right * ((i - (stack.Value.Count - 1) * 0.5f) * width);
                rect.sizeDelta = sprite.rect.size;
                var image = marker.GetComponent<Image>();
                image.raycastTarget = false;
                byte color = stack.Value[i];
                image.sprite = GuiltSpritePalette.GetMapMarker(color, sprite);
                if (color == Protocol.SupremeColorIndex)
                    marker.AddComponent<AnimatedGuiltMarker>().Initialize(image, sprite);
            }
        }
    }

    private static void AddMarker(Dictionary<CellKey, List<byte>> stacks, CellKey key, byte color)
    {
        if (!stacks.TryGetValue(key, out var colors))
            stacks.Add(key, colors = new List<byte>());
        colors.Add(color);
    }
}

[HarmonyPatch(typeof(GuiltRecoverEffect), "LateUpdate")]
internal static class GuiltPickupTintPatch
{
    private static void Postfix(GuiltRecoverEffect __instance)
    {
        if (GuiltSync.Active && __instance.GetComponent<GuiltFragmentTint>() == null)
            __instance.gameObject.AddComponent<GuiltFragmentTint>().Initialize(PlayerNameColors.Selected, true);
    }
}

internal sealed class AnimatedGuiltMarker : MonoBehaviour
{
    private Image _image;
    private Sprite _fallback;

    internal void Initialize(Image image, Sprite fallback)
    {
        _image = image;
        _fallback = fallback;
    }

    private void LateUpdate()
    {
        if (_image == null || _fallback == null || !GuiltSync.Active)
            return;
        var sprite = GuiltSpritePalette.GetMapMarker(Protocol.SupremeColorIndex, _fallback);
        if (_image.sprite != sprite)
            _image.sprite = sprite;
    }
}

internal sealed class GuiltFragmentTint : MonoBehaviour
{
    private SpriteRenderer[] _sprites;
    private Sprite[] _original;
    private Sprite[] _replacement;
    private byte _color;
    private bool _personal;
    private bool _bridgeFromVanish;

    internal void Initialize(byte color, bool personal, bool bridgeFromVanish = false)
    {
        _color = color;
        _personal = personal;
        _bridgeFromVanish = bridgeFromVanish;
        _sprites = GetComponentsInChildren<SpriteRenderer>(true);
        _original = new Sprite[_sprites.Length];
        _replacement = new Sprite[_sprites.Length];
        ApplyPalette();
    }

    private void LateUpdate()
    {
        if (_sprites == null)
            return;
        if (_personal && !GuiltSync.Active)
        {
            for (int i = 0; i < _sprites.Length; i++)
                if (_sprites[i] != null && _sprites[i].sprite == _replacement[i] && _original[i] != null)
                    _sprites[i].sprite = _original[i];
            Destroy(this);
            return;
        }
        ApplyPalette();
    }

    private void ApplyPalette()
    {
        byte color = _personal ? PlayerNameColors.Selected : _color;
        for (int i = 0; i < _sprites.Length; i++)
        {
            var renderer = _sprites[i];
            if (renderer == null)
                continue;
            if (renderer.sprite != _replacement[i])
                _original[i] = renderer.sprite;
            if (_bridgeFromVanish && _original[i] != null &&
                _original[i].name.StartsWith(GuiltSpritePalette.WorldPrefix, StringComparison.Ordinal))
                _bridgeFromVanish = false;
            _replacement[i] = GuiltSpritePalette.Get(_original[i], color, _bridgeFromVanish);
            renderer.sprite = _replacement[i];
        }
    }
}

internal sealed class GuiltOneShot : MonoBehaviour
{
    private SpriteRenderer _renderer;
    private Sprite[] _frames;
    private float _start;
    private float _duration;
    private bool _reverse;
    private string _appearanceSound;
    private Color _visibleTint;
    private Action _onComplete;

    internal bool Initialize(SpriteRenderer renderer, Sprite template, byte color, float duration, bool pickup,
        bool reverse, string appearanceSound, Action onComplete)
    {
        _renderer = renderer;
        _start = reverse ? -1f : Time.unscaledTime;
        _duration = duration;
        _reverse = reverse;
        _appearanceSound = appearanceSound;
        _onComplete = onComplete;
        string prefix = pickup ? GuiltSpritePalette.PickupPrefix : GuiltSpritePalette.VanishPrefix;
        _frames = new Sprite[pickup ? 23 : 8];
        foreach (var sprite in Resources.FindObjectsOfTypeAll<Sprite>())
        {
            if (!sprite.name.StartsWith(prefix, System.StringComparison.Ordinal) ||
                !int.TryParse(sprite.name.Substring(prefix.Length), out int index) || index < 0 || index >= _frames.Length)
                continue;
            _frames[index] = GuiltSpritePalette.Get(sprite, color);
        }
        for (int i = 0; i < _frames.Length; i++)
            if (_frames[i] == null)
                _frames[i] = GuiltSpritePalette.GetEffectFrame(prefix, i, color, template);
        if (_frames.All(frame => frame == null))
            return false;
        if (reverse)
        {
            _renderer.sprite = _frames[_frames.Length - 1] ?? _frames.Last(frame => frame != null);
            _visibleTint = _renderer.color;
            var hidden = _visibleTint;
            hidden.a = 0f;
            _renderer.color = hidden;
        }
        LateUpdate();
        return true;
    }

    private void LateUpdate()
    {
        if (_frames == null)
            return;
        if (_start < 0f)
        {
            Bounds bounds = _renderer.bounds;
            if (!GuiltSync.IsInView(bounds.min, bounds.max))
                return;
            _start = Time.unscaledTime;
            _renderer.color = _visibleTint;
            GuiltSync.PlayNativeAudio(_appearanceSound, transform.position, visible: true);
        }
        float elapsed = Time.unscaledTime - _start;
        if (elapsed >= _duration)
        {
            var complete = _onComplete;
            _onComplete = null;
            _renderer.enabled = false;
            Destroy(gameObject);
            complete?.Invoke();
            return;
        }
        int frame = Mathf.Min(_frames.Length - 1, Mathf.FloorToInt(elapsed / _duration * _frames.Length));
        var sprite = _frames[_reverse ? _frames.Length - 1 - frame : frame];
        if (sprite != null)
            _renderer.sprite = sprite;
    }
}
