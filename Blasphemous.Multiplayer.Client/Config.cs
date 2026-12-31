namespace Blasphemous.Multiplayer.Client
{
    [System.Serializable]
    public class Config
    {
        public float notificationDisplaySeconds;
        public bool displayNametags;
        public bool displayOwnNametag;
        public bool showPlayersOnMap;
        public bool showOtherTeamOnMap;
        public bool enablePvP;
        public bool enableFriendlyFire;
        public string steamInviteFriend = string.Empty;
        public SyncSettings syncSettings;

        // Default config
        public Config()
        {
            notificationDisplaySeconds = 4f;
            displayNametags = true;
            displayOwnNametag = true;
            showPlayersOnMap = true;
            showOtherTeamOnMap = false;
            enablePvP = true;
            enableFriendlyFire = false;
            syncSettings = new SyncSettings();
        }

        [System.Serializable]
        public class SyncSettings
        {
            public bool inventoryItems;
            public bool swordSkills; // Legacy config key. Skill purchases are always personal.
            public bool worldState; // Split into further sections maybe
            public bool mapCells;

            // Default sync settings
            public SyncSettings()
            {
                // Co-op players keep their own pickups and inventory by default.
                inventoryItems = false;
                swordSkills = false;
                worldState = true;
                mapCells = true;
            }
        }
    }
}
