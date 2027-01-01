using Blasphemous.Multiplayer.Common.Enums;
using Blasphemous.Multiplayer.Client.Notifications;
using Framework.Inventory;
using Framework.Managers;
using HarmonyLib;

namespace Blasphemous.Multiplayer.Client.ProgressSync.Helpers
{
    public class QuestItemHelper : IProgressHelper
    {
        public void ApplyProgress(ProgressUpdate progress)
        {
            if (PersonalPickupSync.IsChalice(progress.Id))
                return;
            if (progress.Value == 1)
                Core.InventoryManager.RemoveQuestItem(progress.Id);
            else
                Core.InventoryManager.AddQuestItem(progress.Id);
        }

        public string GetProgressNotification(ProgressUpdate progress)
        {
            QuestItem questItem = Core.InventoryManager.GetQuestItem(progress.Id);
            return progress.Value == 0 && questItem != null ? $"{NotificationText.English("itmnot")} {NotificationText.EnglishCaption(questItem)}" : null;
        }

        public void SendAllProgress()
        {
            foreach (QuestItem questItem in Core.InventoryManager.GetQuestItemOwned())
            {
                if (PersonalPickupSync.IsChalice(questItem.id))
                    continue;
                ProgressUpdate progress = new ProgressUpdate(questItem.id, ProgressType.QuestItem, 0);
                Main.Multiplayer.NetworkManager.SendProgress(progress);
            }
        }
    }

    [HarmonyPatch(typeof(InventoryManager), "AddQuestItem", typeof(QuestItem))]
    class InventoryQuestItem_Patch
    {
        public static void Postfix(QuestItem questItem)
        {
            if (!Main.Multiplayer.ProgressManager.CurrentlyUpdatingProgress)
            {
                if (questItem == null || PersonalPickupSync.IsChalice(questItem.id))
                    return;

                ProgressUpdate progress = new ProgressUpdate(questItem.id, ProgressType.QuestItem, 0);
                Main.Multiplayer.NetworkManager.SendProgress(progress);
            }
        }
    }
    [HarmonyPatch(typeof(InventoryManager), "RemoveQuestItem", typeof(QuestItem))]
    class InventoryQuestItemRemove_Patch
    {
        public static void Postfix(QuestItem questItem)
        {
            if (!Main.Multiplayer.ProgressManager.CurrentlyUpdatingProgress)
            {
                if (questItem == null || PersonalPickupSync.IsChalice(questItem.id))
                    return;

                ProgressUpdate progress = new ProgressUpdate(questItem.id, ProgressType.QuestItem, 1);
                Main.Multiplayer.NetworkManager.SendProgress(progress);
            }
        }
    }
}
