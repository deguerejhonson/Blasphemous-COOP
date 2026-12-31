using Blasphemous.Multiplayer.Common.Enums;

namespace Blasphemous.Multiplayer.Client.ProgressSync
{
    public class ProgressUpdate
    {
        private readonly string id;
        public string Id => id;

        private readonly ProgressType type;
        public ProgressType Type => type;

        private readonly byte value;
        public byte Value => value;
        internal bool IsSnapshot { get; }

        public ProgressUpdate(string id, ProgressType type, byte value) : this(id, type, value, false) { }

        internal ProgressUpdate(string id, ProgressType type, byte value, bool isSnapshot)
        {
            this.id = id;
            this.type = type;
            this.value = value;
            IsSnapshot = isSnapshot;
        }

        public bool ShouldSyncProgress(Config config)
        {
            bool steamSession = Main.Multiplayer?.SteamSessionManager?.IsInLobby == true;
            return type switch
            {
                ProgressType.Bead or
                ProgressType.Prayer or
                ProgressType.Relic or
                ProgressType.Heart or
                ProgressType.Collectible or
                ProgressType.QuestItem => false, // Inventory and pickups stay personal in co-op.

                // Keep the old wire IDs reserved. A peer cannot buy skills or raise the sword for us.
                ProgressType.PlayerStat or
                ProgressType.SwordSkill => false,

                ProgressType.MapCell => config.syncSettings.mapCells,

                ProgressType.Flag => config.syncSettings.worldState && !PersonalPickupSync.IsPersonalQuestSceneFlag(id) &&
                    (!steamSession || !PersonalPickupSync.IsVesselFlag(id)),

                ProgressType.PersistentObject or
                ProgressType.Teleport or
                ProgressType.ChurchDonation or
                ProgressType.MiriamStatus => config.syncSettings.worldState,

                _ => false
            };
        }
    }
}
