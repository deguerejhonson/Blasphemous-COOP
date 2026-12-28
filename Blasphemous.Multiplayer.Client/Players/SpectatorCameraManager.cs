using Blasphemous.ModdingAPI;
using Com.LuisPedroFonseca.ProCamera2D;
using Gameplay.GameControllers.Camera;
using Gameplay.GameControllers.Entities;
using Gameplay.GameControllers.Penitent;
using HarmonyLib;
using Framework.Managers;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Blasphemous.Multiplayer.Client.Players
{
    /// <summary>
    /// Keeps the spectator on the selected teammate through native room changes.
    /// </summary>
    public class SpectatorCameraManager
    {
        private readonly List<string> _livingPlayers = new();
        private bool _spectating;
        private Transform _currentCameraTarget;
        private bool _bossFight;
        private OtherPlayerScript _followedPlayer;
        private string _followedName;
        private ProCamera2D _freeRoamCamera;
        private bool _originalFollowVertical;
        private ProCamera2D _cameraBeforeAbyss;
        private bool _followVerticalBeforeAbyss;
        private float _abyssTime;
        private Transform _safeBodyView;
        private Vector3 _lastSafePosition;
        private float _lowestBodyView;
        private Penitent _body;
        private string _deathRoom;
        private string _travelRoom;
        private string _checkpointRoom;
        private string _checkpointId;
        private Vector3 _deathPosition;
        private bool _bodySpriteVisible;
        private bool _returningToRespawn;
        private bool _returnAfterDisconnect;

        internal bool IsViewingOtherRoom => (_spectating || _travelRoom != null || _returnAfterDisconnect) &&
            _deathRoom != null && Core.LevelManager?.currentLevel?.LevelName != _deathRoom;
        internal bool IsChangingView => _travelRoom != null;

        internal void RememberAbyssCamera()
        {
            if (_spectating)
                return;

            _cameraBeforeAbyss = Core.Logic?.Penitent?.CameraManager?.ProCamera2D;
            if (_cameraBeforeAbyss != null)
            {
                _followVerticalBeforeAbyss = _cameraBeforeAbyss.FollowVertical;
                _abyssTime = Time.realtimeSinceStartup;
            }
        }

        public void BeginSpectating(bool bossFight)
        {
            if (_spectating)
                return;
            _spectating = true;
            _bossFight = bossFight;
            _followedPlayer = null;
            _followedName = null;
            _currentCameraTarget = null;
            _body = Core.Logic?.Penitent;
            _deathRoom = Core.LevelManager?.currentLevel?.LevelName;
            _checkpointRoom = Core.SpawnManager?.GetActivePriedieuScene();
            _checkpointId = Core.SpawnManager?.GetActivePriedieuId();
            _returningToRespawn = false;
            if (_body != null)
            {
                _deathPosition = _body.transform.position;
                _bodySpriteVisible = _body.SpriteRenderer?.enabled == true;
            }
            PrepareBodyView();
            Main.Multiplayer.NotificationManager.SetSpectatorHint(true);
            if (_bossFight)
                Update();
        }

        public void Update()
        {
            if (_returnAfterDisconnect)
            {
                if (_travelRoom == null && Core.LevelManager?.InsideChangeLevel == false &&
                    (!IsViewingOtherRoom || !TryTravel(_deathRoom, returningForRespawn: true)))
                    ClearBody();
                return;
            }
            if (!_spectating || !Main.Multiplayer.NetworkManager.IsConnected || _returningToRespawn ||
                Core.LevelManager?.InsideChangeLevel != false)
                return;

            if (!_bossFight)
                UpdateFreeRoamCamera();

            RefreshLivingPlayers();
            int index = _livingPlayers.IndexOf(_followedName);
            bool switchedManually = Input.GetKeyDown(KeyCode.Tab);
            if (switchedManually)
                index++;
            else if (index < 0 && _bossFight)
                index = 0;

            if (index >= _livingPlayers.Count)
                index = _bossFight && _livingPlayers.Count > 0 ? 0 : -1;

            _followedName = index >= 0 ? _livingPlayers[index] : null;
            var followed = _followedName != null
                ? Main.Multiplayer.OtherPlayerManager.FindConnectedPlayer(_followedName) : null;
            string room = Core.LevelManager.currentLevel?.LevelName;
            string desiredRoom = followed != null ? followed.CurrentScene : _deathRoom;
            if (!_bossFight && desiredRoom != room && !string.IsNullOrEmpty(desiredRoom) && TryTravel(desiredRoom))
                return;

            _followedPlayer = followed != null && followed.CurrentScene == room ? ActiveTarget(_followedName) : null;
            if (_followedPlayer != null)
                SetCameraTarget(_followedPlayer.VisualRoot);
            else
                SetCameraTarget(GetBodyView(room == _deathRoom));

            if (switchedManually && _livingPlayers.Count > 0)
                Main.Multiplayer.NotificationManager.DisplayNotification(_followedName != null
                    ? "Watching " + _followedName : "Watching your Penitent");
        }

        private bool TryTravel(string room, bool returningForRespawn = false)
        {
            var levels = Core.LevelManager;
            if (_travelRoom != null || (!returningForRespawn && Core.UI?.Fade?.IsActive == true) ||
                _body == null || !_body.Dead || Core.Logic?.Penitent != _body ||
                room == "MainMenu" || !levels.DEBUG_GetAllLevelsName().Contains(room))
                return false;

            _travelRoom = room;
            _body.transform.SetParent(null, true);
            Object.DontDestroyOnLoad(_body.gameObject);
            _currentCameraTarget = null;
            levels.ChangeLevel(room, false, !returningForRespawn, false, null);
            return true;
        }

        internal void PrepareToRespawn() => _returningToRespawn = _spectating;

        internal bool ReturnBeforeRespawn() =>
            _returningToRespawn && IsViewingOtherRoom &&
            (IsChangingView || TryTravel(_deathRoom, returningForRespawn: true));

        internal void RoomLoaded(string room)
        {
            if (_travelRoom == null)
                return;
            _travelRoom = null;

            if (_body != null && _body == Core.Logic?.Penitent)
            {
                Scene scene = SceneManager.GetActiveScene();
                if (scene.IsValid() && scene.isLoaded)
                    SceneManager.MoveGameObjectToScene(_body.gameObject, scene);
                if (room == _deathRoom)
                    _body.transform.position = _deathPosition;
                if (_body.SpriteRenderer != null)
                    _body.SpriteRenderer.enabled = room == _deathRoom && _bodySpriteVisible;
            }
            Core.SpawnManager?.SetActivePriedieuManually(_checkpointRoom, _checkpointId);
            if (!_spectating && (!_returnAfterDisconnect || room == _deathRoom))
                ClearBody();
        }

        public void EndSpectating(bool returnToBody = false)
        {
            if (!_spectating)
                return;

            _returnAfterDisconnect = returnToBody && _body != null && _body.Dead &&
                (IsViewingOtherRoom || IsChangingView);
            _spectating = false;
            Main.Multiplayer.NotificationManager.SetSpectatorHint(false);
            _followedPlayer = null;
            _followedName = null;
            RestoreBodyView();
            ReleaseFreeRoamCamera();
            _cameraBeforeAbyss = null;
            if (_travelRoom == null && !_returnAfterDisconnect)
                ClearBody();
            RestoreLocalCamera();
        }

        private void ClearBody()
        {
            _body = null;
            _deathRoom = null;
            _checkpointRoom = _checkpointId = null;
            _returningToRespawn = false;
            _returnAfterDisconnect = false;
        }

        [HarmonyPatch(typeof(SpawnManager), "CreatePlayer")]
        private static class KeepSpectatorDead
        {
            private static void Prefix(SpawnManager __instance, ref Vector3 __0, ref bool __2)
            {
                var spectator = Main.Multiplayer?.SpectatorCameraManager;
                if (spectator?.IsChangingView != true || spectator._body == null ||
                    spectator._body != Core.Logic?.Penitent)
                    return;
                __2 = false;
                bool returning = spectator._travelRoom == spectator._deathRoom;
                if (returning)
                    __0 = spectator._deathPosition;
                __instance.HidePlayerInNextSpawn = !returning;
            }
        }

        [HarmonyPatch(typeof(EntityStats), nameof(EntityStats.SetCurrentPersistentState))]
        private static class KeepSpectatorLife
        {
            private static bool Prefix(EntityStats __instance) =>
                Main.Multiplayer?.SpectatorCameraManager?.IsChangingView != true ||
                __instance != Core.Logic?.Penitent?.Stats;
        }

        [HarmonyPatch(typeof(Penitent), nameof(Penitent.CherubRespawn))]
        private static class HideSpectatorRespawnEffect
        {
            private static bool Prefix() => Main.Multiplayer?.SpectatorCameraManager?.IsChangingView != true;
        }

        [HarmonyPatch(typeof(NewMapManager), nameof(NewMapManager.RevealCellInPosition))]
        private static class PreserveExploration
        {
            private static bool Prefix() => Main.Multiplayer?.SpectatorCameraManager?.IsViewingOtherRoom != true;
        }

        private void PrepareBodyView()
        {
            RestoreBodyView();
            var local = Core.Logic?.Penitent;
            var level = Core.LevelManager;
            var cameraManager = local?.CameraManager;
            _lastSafePosition = level != null && level.LastSafeLevel == level.currentLevel?.LevelName
                ? level.LastSafePosition
                : cameraManager?.ProCamera2D != null ? cameraManager.ProCamera2D.transform.position
                    : local != null ? local.transform.position : Vector3.zero;
            float roomBottom = Map.MapManager.GetRoomBottom(level?.currentLevel?.LevelName);
            _lowestBodyView = roomBottom;

            var boundaries = cameraManager?.ProCamera2DGeometryBoundaries;
            if (boundaries != null && boundaries.enabled)
            {
                float lowerBoundary = float.PositiveInfinity;
                foreach (Collider2D collider in Object.FindObjectsOfType<Collider2D>())
                    if (collider.enabled && (boundaries.BoundariesLayerMask.value & (1 << collider.gameObject.layer)) != 0)
                        lowerBoundary = Mathf.Min(lowerBoundary, collider.bounds.min.y);
                _lowestBodyView = Mathf.Min(_lowestBodyView, lowerBoundary);
            }

            _lowestBodyView = float.IsPositiveInfinity(_lowestBodyView) ? float.NegativeInfinity : _lowestBodyView - 1f;
        }

        private Transform GetBodyView(bool inDeathRoom)
        {
            var local = Core.Logic?.Penitent;
            if (_safeBodyView == null)
                _safeBodyView = new GameObject("Death camera body target").transform;

            if (!inDeathRoom)
            {
                var camera = local?.CameraManager?.ProCamera2D;
                if (camera != null)
                    _safeBodyView.position = camera.transform.position;
                return _safeBodyView;
            }

            Vector3 point = _lastSafePosition;
            if (local != null)
            {
                var sprite = local.SpriteRenderer;
                Vector3 renderedBody = sprite != null && sprite.enabled && sprite.sprite != null
                    ? sprite.bounds.center : local.transform.position;
                if (renderedBody.y >= _lowestBodyView)
                    point = renderedBody;
            }
            _safeBodyView.position = point;
            return _safeBodyView;
        }

        private void RestoreBodyView()
        {
            if (_safeBodyView != null)
                Object.Destroy(_safeBodyView.gameObject);
            _safeBodyView = null;
        }

        private void UpdateFreeRoamCamera()
        {
            var camera = Core.Logic?.Penitent?.CameraManager?.ProCamera2D;
            if (camera == null)
                return;

            if (_freeRoamCamera != camera)
            {
                ReleaseFreeRoamCamera();
                bool recentAbyss = _cameraBeforeAbyss == camera && Time.realtimeSinceStartup - _abyssTime < 10f;
                _originalFollowVertical = recentAbyss ? _followVerticalBeforeAbyss : camera.FollowVertical;
                _cameraBeforeAbyss = null;
                _freeRoamCamera = camera;
            }

            camera.FollowVertical = true;
        }

        private void ReleaseFreeRoamCamera()
        {
            if (_freeRoamCamera != null)
                _freeRoamCamera.FollowVertical = _originalFollowVertical;
            _freeRoamCamera = null;
        }

        private void RestoreLocalCamera()
        {
            _currentCameraTarget = null;
            CameraManager cameraManager = Core.Logic?.Penitent != null
                ? Core.Logic.Penitent.CameraManager
                : null;
            if (cameraManager != null)
                cameraManager.UpdateNewCameraParams();
        }

        private void RefreshLivingPlayers()
        {
            _livingPlayers.Clear();
            var multiplayer = Main.Multiplayer;
            if (_bossFight)
            {
                foreach (OtherPlayerScript player in multiplayer.OtherPlayerManager.AllActivePlayers)
                    if (player != null && !player.IsDead && player.Team == multiplayer.PlayerTeam)
                        _livingPlayers.Add(player.PlayerName);
                return;
            }

            foreach (PlayerStatus player in multiplayer.OtherPlayerManager.AllConnectedPlayers)
                if (player != null && player.Team == multiplayer.PlayerTeam && !player.IsWatchingOtherRoom &&
                    player.HealthPercent != 0 &&
                    (!string.IsNullOrEmpty(player.CurrentScene) || player.Name == _followedName) &&
                    !multiplayer.WorldResetManager.IsTeammateDead(player.Name) && ActiveTarget(player.Name)?.IsDead != true)
                    _livingPlayers.Add(player.Name);
        }

        private static OtherPlayerScript ActiveTarget(string name)
        {
            foreach (var player in Main.Multiplayer.OtherPlayerManager.AllActivePlayers)
                if (player != null && player.PlayerName == name)
                    return player;
            return null;
        }

        private void SetCameraTarget(Transform target)
        {
            if (target == null)
                return;

            CameraManager cameraManager = Core.Logic?.Penitent != null
                ? Core.Logic.Penitent.CameraManager
                : null;
            ProCamera2D camera = cameraManager != null ? cameraManager.ProCamera2D : null;
            if (camera == null)
                return;
            if (target == _currentCameraTarget && camera.CameraTargets.Count == 1 &&
                camera.CameraTargets[0].TargetTransform == target)
                return;

            // The normal camera frames the path ahead. In free roam spectating,
            // keep the frame close to the teammate when the room clamps the camera.
            float verticalOffset = target == _safeBodyView ? 0f : _bossFight ? 6f : 1f;
            camera.RemoveAllCameraTargets(0);
            camera.AddCameraTarget(target, 1, 1, 0, new Vector2(0, verticalOffset));
            _currentCameraTarget = target;
        }
    }

    [HarmonyPatch(typeof(CheckTrap), "AbyssTrapDamage")]
    internal static class AbyssSpectatorCameraPatch
    {
        private static void Prefix(CheckTrap __instance)
        {
            var multiplayer = Main.Multiplayer;
            var local = Core.Logic?.Penitent;
            if (multiplayer?.NetworkManager.IsConnected == true && local != null && __instance.EntityOwner == local)
                multiplayer.SpectatorCameraManager.RememberAbyssCamera();
        }
    }
}
