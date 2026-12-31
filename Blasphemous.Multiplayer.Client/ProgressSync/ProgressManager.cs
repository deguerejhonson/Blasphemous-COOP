using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Client.Data;
using Blasphemous.Multiplayer.Client.ProgressSync.Helpers;
using Blasphemous.Multiplayer.Common.Enums;
using Framework.FrameworkCore;
using Framework.Managers;
using System.Collections.Generic;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.ProgressSync
{
    public class ProgressManager
    {
        // Only enabled when processing & applying the queued progress updates
        public bool CurrentlyUpdatingProgress { get; private set; }
        internal bool ApplyingReceivedProgress { get; private set; }

        // Whether or not all of this player's progress has been sent to the server
        // Reset whenever disconnecting or changing teams
        private bool _sentAllProgress = false;
        internal bool SendingInitialProgress { get; private set; }

        // Progress updates are queued when received from the server until you are inside of a game
        private readonly List<ProgressUpdate> progressQueue = new();

        // Save data of pers. object ids that have been interacted with
        private List<string> interactedPersistenceObjects = new ();
        public List<string> SaveInteractedObjects() => new List<string>(interactedPersistenceObjects);

        public void LoadInteractedObjects(List<string> objects) =>
            interactedPersistenceObjects = objects == null ? new List<string>() : new List<string>(objects);

        public void ClearInteractedObjects() => interactedPersistenceObjects = new List<string>();

        // Helper interfaces for applying / obtaining progress updates
        private readonly Dictionary<ProgressType, IProgressHelper> progressHelpers = new ()
        {
            { ProgressType.Bead, new BeadHelper() },
            { ProgressType.Prayer, new PrayerHelper() },
            { ProgressType.Relic, new RelicHelper() },
            { ProgressType.Heart, new HeartHelper() },
            { ProgressType.Collectible, new CollectibleHelper() },
            { ProgressType.QuestItem, new QuestItemHelper() },
            { ProgressType.PlayerStat, new StatHelper() },
            { ProgressType.MapCell, new MapCellHelper() },
            { ProgressType.Flag, new FlagHelper() },
            { ProgressType.PersistentObject, new PersistentObjectHelper() },
            { ProgressType.Teleport, new TeleportHelper() },
            { ProgressType.ChurchDonation, new ChurchDonationHelper() },
            { ProgressType.MiriamStatus, new MiriamHelper() },
        };

        public bool ReceiveProgress(ProgressUpdate progress)
        {
            if (!progress.ShouldSyncProgress(Main.Multiplayer.config))
                return false;

            progressQueue.Add(progress);
            return true;
        }

        public void Update()
        {
            bool previous = BeginRemoteAction();
            ApplyingReceivedProgress = true;
            try
            {
                for (int i = 0; i < progressQueue.Count; i++)
                    ApplyProgress(progressQueue[i]);
            }
            finally
            {
                progressQueue.Clear();
                ApplyingReceivedProgress = false;
                EndRemoteAction(previous);
            }
        }

        private void ApplyProgress(ProgressUpdate progress)
        {
            if (!progressHelpers.TryGetValue(progress.Type, out IProgressHelper helper))
            {
                ModLog.Error("Error: Progress type doesn't exist: " + progress.Type);
                return;
            }

            helper.ApplyProgress(progress);
        }

        public string GetProgressNotification(ProgressUpdate progress)
        {
            if (!progressHelpers.TryGetValue(progress.Type, out IProgressHelper helper))
            {
                ModLog.Error("Error: Progress type doesn't exist: " + progress.Type);
                return null;
            }

            return helper.GetProgressNotification(progress);
        }

        // Called when interacting with pers. object - determine whether to send it or not
        public void UsePersistentObject(string persistentId)
        {
            string scene = Core.LevelManager.currentLevel.LevelName;
            int objectSceneIdx = PersistentStates.getObjectSceneIndex(scene, persistentId);
            string objectSceneId = scene + "~" + objectSceneIdx;

            // Make sure this pers. object should sync & isn't already activated
            if (objectSceneIdx < 0 || PersistentStates.isIndividualPickup(scene, objectSceneIdx) || IsObjectInteracted(objectSceneId))
                return;

            // Update save game data & send this object
            AddInteractedObject(objectSceneId);
            ProgressUpdate progress = new ProgressUpdate(objectSceneId, ProgressType.PersistentObject, Helpers.PersistentObjects.WorldLeverSync.RecordingLinkedProgress ? Helpers.PersistentObjects.WorldLeverSync.LinkedProgress : (byte)0);
            Main.Multiplayer.NetworkManager.SendProgress(progress);
        }

        // Called when sending all data upon connecting to server and loading game
        public void SendAllProgress()
        {
            if (_sentAllProgress)
                return;
            _sentAllProgress = true;

            // The host supplies the starting world. A Steam guest still sends
            // discoveries and actions actually made during this connection.
            if (Main.Multiplayer.NetworkManager.IsSteamGuest)
                return;

            SendingInitialProgress = true;
            try
            {
                foreach (IProgressHelper helper in progressHelpers.Values)
                    helper.SendAllProgress();
            }
            finally
            {
                SendingInitialProgress = false;
            }
        }

        internal bool BeginRemoteAction()
        {
            bool previous = CurrentlyUpdatingProgress;
            CurrentlyUpdatingProgress = true;
            return previous;
        }

        internal void EndRemoteAction(bool previous) => CurrentlyUpdatingProgress = previous;

        public void ResetProgressSentStatus()
        {
            _sentAllProgress = false;
            progressQueue.Clear();
        }

        public void LevelLoaded(string scene)
        {
            if (Main.Multiplayer.NetworkManager.IsConnected)
                Helpers.PersistentObjects.ConfessorStatueSync.RestoreOnEntry();
            foreach (PersistentObject persistence in Object.FindObjectsOfType<PersistentObject>())
            {
                if (!Helpers.PersistentObjects.WorldShortcutSync.MatchesRoom(persistence, scene))
                    continue;
                int objectSceneIdx = PersistentStates.getObjectSceneIndex(scene, persistence.GetPersistenID());
                string objectSceneId = scene + "~" + objectSceneIdx;

                // This object does not even sync or hasn't been interacted with yet
                if (objectSceneIdx < 0 || PersistentStates.isIndividualPickup(scene, objectSceneIdx) ||
                    !IsObjectInteracted(objectSceneId)) continue;

                RestorePersistentObject(persistence);
            }
        }

        internal static PersistentObject RestoringObject { get; private set; }

        internal static void RestorePersistentObject(PersistentObject persistence)
        {
            var previous = RestoringObject;
            var audio = WorldNativeAudioSync.EnterPersistentRestore();
            RestoringObject = persistence;
            try
            {
                persistence.SetCurrentPersistentState(null, false, null);
            }
            finally
            {
                RestoringObject = previous;
                WorldNativeAudioSync.Restore(audio);
            }
        }

        // Checks whether or not a persistent object has been interacted with
        public bool IsObjectInteracted(string objectSceneId)
        {
            return interactedPersistenceObjects.Contains(objectSceneId);
        }

        public void AddInteractedObject(string objectSceneId)
        {
            if (!IsObjectInteracted(objectSceneId))
                interactedPersistenceObjects.Add(objectSceneId);
        }

        public List<string> GetAllInteractedObjects()
        {
            return interactedPersistenceObjects;
        }
    }
}
