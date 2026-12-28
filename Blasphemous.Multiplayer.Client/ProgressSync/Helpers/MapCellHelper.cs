using Framework.Managers;
using Framework.Map;
using HarmonyLib;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.ProgressSync.Helpers
{
    public class MapCellHelper : IProgressHelper
    {
        public void ApplyProgress(ProgressUpdate progress)
        {
            Main.Multiplayer.MapManager.RevealSharedDiscovery(progress.Id, progress.IsSnapshot);
        }

        public string GetProgressNotification(ProgressUpdate progress)
        {
            return null;
        }

        public void SendAllProgress()
        {
            Main.Multiplayer.MapManager.ShareInitialDiscoveries();
        }
    }

    [HarmonyPatch(typeof(NewMapManager), "RevealCellInPosition")]
    class NewMapManager_Patch
    {
        public static void Prefix(NewMapManager __instance, Vector2 position, MapData ___CurrentMap)
        {
            var multiplayer = Main.Multiplayer;
            if (multiplayer?.NetworkManager.IsConnected != true || multiplayer.ProgressManager.CurrentlyUpdatingProgress ||
                ___CurrentMap?.CellsByZone == null || !___CurrentMap.CellsByZone.TryGetValue(__instance.CurrentScene, out var cells))
                return;
            foreach (CellData cell in cells)
                if (cell.Bounding.Contains(position) && !cell.Revealed)
                    multiplayer.MapManager.ShareCell(___CurrentMap, cell);
        }
    }

    [HarmonyPatch(typeof(NewMapManager), nameof(NewMapManager.SetSecret),
        new[] { typeof(string), typeof(string), typeof(bool) })]
    internal static class MapSecretDiscoveryPatch
    {
        private static void Postfix(string __0, string __1, bool __2, bool __result)
        {
            if (__2 && __result)
                Main.Multiplayer?.MapManager.ShareSecret(__0, __1);
        }
    }
}
