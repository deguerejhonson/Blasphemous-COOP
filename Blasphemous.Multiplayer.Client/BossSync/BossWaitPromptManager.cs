using Framework.Managers;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.BossSync
{
    public sealed class BossWaitPromptManager
    {
        private float _since = -1f;
        private bool _shown;
        private float _refreshAt;

        public void OnLevelLoaded()
        {
            _since = -1f;
            _shown = false;
            Main.Multiplayer.NotificationManager.HideBossWaitNotification();
        }

        public void Update()
        {
            var mp = Main.Multiplayer;
            bool waiting = mp.NetworkManager.IsConnected && mp.CurrentlyInLevel &&
                Core.LevelManager?.InsideChangeLevel == false && !mp.SpectatorCameraManager.IsViewingOtherRoom &&
                (WorldEventSync.IsWaiting || SpecialEncounterSync.IsWaiting || mp.BossSyncManager.HasHeldTransition) &&
                mp.WorldResetManager.HasConnectedTeammate() &&
                !mp.BossSyncManager.HasStartedBossPresentationInCurrentScene && !mp.BossSyncManager.GuestHasHostCombatSignal;
            if (!waiting)
            {
                if (_shown) OnLevelLoaded();
                _since = -1f;
                return;
            }
            float now = Time.realtimeSinceStartup;
            if (_since < 0f) _since = now;
            if ((_shown && now < _refreshAt) || now - _since < 0.35f) return;
            _refreshAt = now + 0.5f;
            _shown = true;
            mp.NotificationManager.DisplayBossWaitNotification("Waiting for other players");
        }
    }
}
