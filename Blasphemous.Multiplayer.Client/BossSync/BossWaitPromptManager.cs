
using Framework.Managers;
using Gameplay.GameControllers.Bosses.BossFight;

using UnityEngine;

namespace Blasphemous.Multiplayer.Client.BossSync
{
    // Displays the waiting message while the boss arena is idle.
    public sealed class BossWaitPromptManager
    {
        private string _promptScene = string.Empty;

        public void OnLevelLoaded()
        {
            _promptScene = string.Empty;
        }

        public void Update()
        {
            bool showPrompt = ShouldShowWaitPrompt();
            string currentScene = Core.LevelManager?.currentLevel?.LevelName ?? string.Empty;
            if (showPrompt && _promptScene != currentScene)
            {
                _promptScene = currentScene;
                Main.Multiplayer.NotificationManager.DisplayBossWaitNotification(
                    "Waiting for other players");
            }
            else if (!showPrompt && _promptScene == currentScene)
            {
                _promptScene = string.Empty;
                Main.Multiplayer.NotificationManager.HideBossWaitNotification();
            }
        }

        private bool ShouldShowWaitPrompt()
        {
            if (!Main.Multiplayer.NetworkManager.IsConnected || !Main.Multiplayer.CurrentlyInLevel)
                return false;
            if (WorldEventSync.IsWaiting)
                return true;
            if (Main.Multiplayer.BossSyncManager.HasStartedBossPresentationInCurrentScene)
                return false;

            string currentScene = Core.LevelManager?.currentLevel?.LevelName ?? string.Empty;
            if (string.IsNullOrEmpty(currentScene) || BossSyncManager.IsDefeatedWardenRoom(currentScene))
                return false;

            if (Common.RoomEncounter.Find(currentScene) != Common.RoomEncounterKind.None)
                return SpecialEncounterSync.IsWaiting;

            BossFightManager[] fights = Object.FindObjectsOfType<BossFightManager>();
            if (fights.Length == 0)
                return false;

            foreach (BossFightManager fight in fights)
            {
                if (fight != null && fight.IsFightStarted)
                    return false;
            }

            return true;
        }

    }
}