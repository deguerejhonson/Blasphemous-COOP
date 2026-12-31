using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Client.Data;
using Blasphemous.Multiplayer.Common.Enums;
using Framework.FrameworkCore;
using Framework.Managers;
using System.Collections.Generic;
using Tools.Level.Actionables;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.ProgressSync.Helpers
{
    public class PersistentObjectHelper : IProgressHelper
    {
        public void ApplyProgress(ProgressUpdate progress)
        {
            string[] sections = progress.Id.Split('~');
            if (sections.Length != 2 || !int.TryParse(sections[1], out int objectSceneIdx) || objectSceneIdx < 0)
                return;
            string objectScene = sections[0];

            // Individual pickups are tracked by each player's own save. Ignore
            // old/server-side shared pickup records so joining cannot hide them.
            if (PersistentStates.isIndividualPickup(objectScene, objectSceneIdx))
                return;

            string objectPersistentId = PersistentStates.getObjectPersistentId(objectScene, objectSceneIdx);
            if (string.IsNullOrEmpty(objectPersistentId))
                return;

            Main.Multiplayer.ProgressManager.AddInteractedObject(progress.Id);
            if (Core.LevelManager?.currentLevel?.LevelName != objectScene)
                return;
            bool linked = !progress.IsSnapshot && progress.Value == PersistentObjects.WorldLeverSync.LinkedProgress;

            // Player just received a pers. object in the same scene - find it and set value immediately
            foreach (PersistentObject persistentObject in Object.FindObjectsOfType<PersistentObject>())
            {
                try
                {
                    if (PersistentObjects.WorldShortcutSync.MatchesRoom(persistentObject, objectScene) &&
                        persistentObject.GetPersistenID() == objectPersistentId)
                    {
                        // The parent might have arrived during loading or be inactive. Gates
                        // and ladders can safely converge on open. Never restart a platform.
                        if (linked && persistentObject is not (Gate or ActionableLadder))
                            return;
                        if (progress.IsSnapshot || (Core.LevelManager.InsideChangeLevel &&
                            PersistentObjects.WorldShortcutSync.IsMapped(persistentObject)))
                            ProgressManager.RestorePersistentObject(persistentObject);
                        else
                            persistentObject.GetCurrentPersistentState("use", false);
                        break;
                    }
                }
                catch (System.NullReferenceException)
                {
                    ModLog.Error("Error: Failed to get persistent id of object");
                }
            }
        }

        public string GetProgressNotification(ProgressUpdate progress)
        {
            return null;
        }

        public void SendAllProgress()
        {
            List<string> objects = Main.Multiplayer.ProgressManager.GetAllInteractedObjects();
            for (int i = 0; i < objects.Count; i++)
            {
                string[] sections = objects[i].Split('~');
                if (sections.Length == 2 && int.TryParse(sections[1], out int objectSceneIdx) &&
                    PersistentStates.isIndividualPickup(sections[0], objectSceneIdx))
                    continue;

                ProgressUpdate progress = new ProgressUpdate(objects[i], ProgressType.PersistentObject, 0);
                Main.Multiplayer.NetworkManager.SendProgress(progress);
            }
        }
    }
}
