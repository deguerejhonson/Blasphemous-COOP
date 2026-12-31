using Blasphemous.CheatConsole;
using Blasphemous.ModdingAPI;
using Blasphemous.ModdingAPI.Helpers;
using Blasphemous.ModdingAPI.Persistence;
using Blasphemous.Multiplayer.Client.Data;
using Blasphemous.Multiplayer.Client.BossSync;
using Blasphemous.Multiplayer.Client.Audio;
using Blasphemous.Multiplayer.Client.ProximitySync;
using Blasphemous.Multiplayer.Client.Steam;
using Blasphemous.Multiplayer.Client.Map;
using Blasphemous.Multiplayer.Client.Network;
using Blasphemous.Multiplayer.Client.Notifications;
using Blasphemous.Multiplayer.Client.Ping;
using Blasphemous.Multiplayer.Client.Players;
using Blasphemous.Multiplayer.Client.ProgressSync;
using Blasphemous.Multiplayer.Client.ProgressSync.Helpers.PersistentObjects;
using Blasphemous.Multiplayer.Client.PvP;
using Blasphemous.Multiplayer.Common.Enums;
using Framework.Managers;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client;

/// <summary>
/// Handles connecting to server, syncing progress, and tracking players
/// </summary>
public class Multiplayer : BlasMod, ISlotPersistentMod<MultiplayerSlotData>, IGlobalPersistentMod<MultiplayerGlobalData>
{
    internal Multiplayer() : base(ModInfo.MOD_ID, ModInfo.MOD_NAME, ModInfo.MOD_AUTHOR, ModInfo.MOD_VERSION) { }

    // Managers
    public AttackManager AttackManager { get; private set; }
    public BossSyncManager BossSyncManager { get; private set; }
    public BossWaitPromptManager BossWaitPromptManager { get; private set; }
    public PlayerAudioSyncManager PlayerAudioSyncManager { get; private set; }
    public ProximityActivationSyncManager ProximityActivationSyncManager { get; private set; }
    public WorldResetManager WorldResetManager { get; private set; }
    internal BreakableSyncManager BreakableSyncManager { get; private set; }
    public SteamSessionManager SteamSessionManager { get; private set; }
    public MainPlayerManager MainPlayerManager { get; private set; }
    public Map.MapManager MapManager { get; private set; }
    public NetworkManager NetworkManager { get; private set; }
    public NotificationManager NotificationManager { get; private set; }
    public OtherPlayerManager OtherPlayerManager { get; private set; }
    public SpectatorCameraManager SpectatorCameraManager { get; private set; }
    public ProgressManager ProgressManager { get; private set; }
    public DamageCalculator DamageCalculator { get; private set; }
    public PingManager PingManager { get; private set; }

    // Game status
    public bool RandomizerMode => ModHelper.IsModLoadedByName("Randomizer");
    public Config config { get; private set; }
    public bool CurrentlyInLevel { get; private set; }

    internal bool CanStartCoop
    {
        get
        {
            var penitent = Core.Logic?.Penitent;
            if (GuestWorldBaseline.IsReturning || !CurrentlyInLevel || !SceneHelper.GameSceneLoaded ||
                penitent == null || penitent.Dead)
                return false;

            if (Core.LevelManager?.currentLevel?.LevelName != "D17Z01S01")
                return true;

            return penitent.SpriteRenderer != null && penitent.SpriteRenderer.enabled &&
                Core.Input?.HasBlocker("PLAYER_LOGIC") != true;
        }
    }

    // Player status
    public string PlayerName { get; private set; }
    public byte PlayerTeam { get; private set; }

    // Set to false when receiving a stat upgrade from someone in the same room & not in randomizer
    // Set to true upon loading a new scene
    // Must be true to naturally obtain stat upgrades and send them
    public bool CanObtainStatUpgrades { get; set; }
    private bool _runInBackgroundBeforeCoop;
    private bool _coOpBackgroundSettingActive;

    /// <summary>
    /// The most recent connectioninfo that should be used as the default
    /// </summary>
    public ConnectionInfo LastConnectionInfo { get; set; } = new();

    protected override void OnInitialize()
    {
        Main.Multiplayer = this;
        LocalizationHandler.RegisterDefaultLanguage("en");

        // Create managers
        AttackManager = new AttackManager(this);
        BossSyncManager = new BossSyncManager();
        BossWaitPromptManager = new BossWaitPromptManager();
        PlayerAudioSyncManager = new PlayerAudioSyncManager();
        ProximityActivationSyncManager = new ProximityActivationSyncManager();
        WorldResetManager = new WorldResetManager();
        BreakableSyncManager = new BreakableSyncManager();
        SteamSessionManager = new SteamSessionManager();
        MainPlayerManager = new MainPlayerManager();
        MapManager = new Map.MapManager();
        NetworkManager = new NetworkManager();
        NotificationManager = new NotificationManager();
        OtherPlayerManager = new OtherPlayerManager();
        SpectatorCameraManager = new SpectatorCameraManager();
        ProgressManager = new ProgressManager();
        DamageCalculator = new DamageCalculator(this);
        PingManager = new PingManager();

        NetworkManager.OnConnect += OnConnect;

        // Initialize data
        config = ConfigHandler.Load<Config>();
        PersistentStates.loadPersistentObjects();
        PlayerName = string.Empty;
        PlayerTeam = 1;
    }

    protected override void OnRegisterServices(ModServiceProvider provider)
    {
        provider.RegisterCommand(new MultiplayerCommand());
    }

    public void OnConnect(string ipAddress, string playerName, string password)
    {
        PlayerName = playerName;
    }

    public void OnDisconnect() => OnDisconnect(NetworkManager.IsConnected);

    internal void OnDisconnect(bool wasConnected)
    {
        bool returnGuestToMenu = !_leavingSave && !SteamSessionManager.IsHost &&
            (wasConnected || GuestWorldBaseline.Ready);

        PingManager.Reset();
        WallJumpRecovery.Clear();
        EnemySync.ResetSessionState();
        GuestWorldBaseline.RestorePersonal(reloadRoom: !_leavingSave && !returnGuestToMenu);
        if (returnGuestToMenu)
            GuestWorldBaseline.ScheduleMenuReturn();
        if (!_leavingSave && !GuestWorldBaseline.IsReturning)
            WorldEventSync.ReleaseHeldTransitions();
        GuiltSync.Reset();
        PenitentSkillVisualSync.ClearRoom();
        PenitentParticleSync.ClearRoom();
        PenitentAbilityAudio.ClearRoom();
        PenitentAbilityExtras.ClearRoom();
        EnemySync.ClearRoom();
        EnemyScaling.Refresh(0);
        WorldMovementSync.ClearTrips();
        WorldMovementSync.ClearRoomState();
        ElevatorDiagnostics.ClearRoomState();
        BossSyncManager.ResetForSceneChange();
        WorldResetManager.Reset();
        BreakableSyncManager.Reset();
        SpectatorCameraManager.EndSpectating(returnToBody: !_leavingSave && !GuestWorldBaseline.IsReturning);
        SteamSessionManager.LeaveSession();
        if (_coOpBackgroundSettingActive)
        {
            Application.runInBackground = _runInBackgroundBeforeCoop;
            _coOpBackgroundSettingActive = false;
        }
        NotificationManager.DisplayNotification(NotificationText.English("dcon"));
        ProgressManager.ResetProgressSentStatus();
        MapManager.ResetSession();
        RemotePortalTravel.ResetArrival();
        PlayerNameColors.ClearAssignment();
        OtherPlayerManager.RemoveAllConnectedPlayers();
        OtherPlayerManager.RemoveAllActivePlayers();
        PlayerName = string.Empty;
    }

    private bool _leavingSave;

    internal void PrepareNativeSaveChange() => EndSessionForSaveChange();

    private void EndSessionForSaveChange()
    {
        GuestWorldBaseline.CancelReturn();
        Main.Instance?.GetComponent<ConnectionDisplay>()?.CancelConnectionAttempt();
        if (NetworkManager.HasConnection)
        {
            ModLog.Info("[CoopSave] Disconnecting before leaving or loading a save");
            _leavingSave = true;
            try
            {
                NetworkManager.Disconnect();
            }
            finally
            {
                _leavingSave = false;
            }
        }
        else
        {
            SteamSessionManager.LeaveSession();
            ProgressManager.ResetProgressSentStatus();
            MapManager.ResetSession();
        }
    }

    protected override void OnLevelLoaded(string oldLevel, string newLevel)
    {
        BossWaitPromptManager.OnLevelLoaded();
        CurrentlyInLevel = newLevel != "MainMenu";
        SpectatorCameraManager.RoomLoaded(newLevel);
        WorldMovementSync.OnRoomLoaded(newLevel);
        if (!CurrentlyInLevel)
            EndSessionForSaveChange();
        NotificationManager.LevelLoaded();
        OtherPlayerManager.LevelLoaded(newLevel);
        ProgressManager.LevelLoaded(newLevel);
        CanObtainStatUpgrades = true;

        if (CurrentlyInLevel && NetworkManager.IsConnected)
        {
            // Entered a new scene
            ModLog.Info("Entering new scene: " + newLevel);

            // Send location, scene, and progress
            bool observing = SpectatorCameraManager.IsViewingOtherRoom;
            if (!observing)
                MainPlayerManager.SendAllLocationData();
            NetworkManager.SendEnterScene(newLevel, observing);
            if (!observing)
            {
                RemotePlayerHitboxSync.SendLocal(force: true);
                RemotePortalTravel.OnLevelEntered(newLevel);
                ProgressManager.SendAllProgress();
            }
        }

    }

    protected override void OnLevelUnloaded(string oldLevel, string newLevel)
    {
        GuiltSync.RoomUnloaded();
        WallJumpRecovery.Clear();
        PenitentSkillVisualSync.ClearRoom();
        PenitentParticleSync.ClearRoom();
        PenitentAbilityAudio.ClearRoom();
        PenitentAbilityExtras.ClearRoom();
        EnemySync.LeaveRoom(oldLevel);
        EnemyScaling.Refresh(0);
        RoomPassageSync.ClearRoom();
        WorldMovementSync.OnRoomUnloading(oldLevel, newLevel);
        ElevatorDiagnostics.ClearRoomState();
        NotificationManager.HideBossWaitNotification();
        BossSyncManager.ResetForSceneChange();

        if (newLevel == "MainMenu")
            EndSessionForSaveChange();
        else if (CurrentlyInLevel && NetworkManager.IsConnected)
        {
            // Left a scene
            ModLog.Info("Leaving old scene");
            NetworkManager.SendLeaveScene();
        }

        CurrentlyInLevel = false;
    }

    protected override void OnLateUpdate()
    {
        SteamSessionManager.Update();
#if COOP_DEBUG_TOOLS
        long startQueue = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        NetworkManager.ProcessQueue();
#if COOP_DEBUG_TOOLS
        CoopFrameTiming.Queue.Add(startQueue);
#endif
        EnemyScaling.Refresh(CurrentlyInLevel && NetworkManager.IsConnected
            ? OtherPlayerManager.ConnectedTeammates(PlayerTeam) : 0);
        GuestWorldBaseline.UpdateReturn();
#if COOP_DEBUG_TOOLS
        CoopConsoleInput.ToggleDebugShortcut();
        DebugMapTeleport.UpdateTravel();
        DebugPenitentHitKill.UpdateGodMode();
#endif
        GuiltSync.Update();
        WallJumpRecovery.CheckLanding();
#if COOP_DEBUG_TOOLS
        long startVfx = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        PenitentSkillVisualSync.UpdateLocal();
        PenitentParticleSync.UpdateLocal();
#if COOP_DEBUG_TOOLS
        CoopVfxTiming.PlayerEffects.Add(startVfx);
#endif
        PenitentAbilityAudio.UpdateLocal();
        PenitentAbilityExtras.UpdateLocal();
#if COOP_DEBUG_TOOLS
        long startEnemies = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        EnemySync.Update();
#if COOP_DEBUG_TOOLS
        CoopFrameTiming.Enemies.Add(startEnemies);
#endif
        RoomPassageSync.Update();
        EnemyLoopAudioSync.Update();
        WorldMovementSync.UpdateRoomState();
#if COOP_DEBUG_TOOLS
        long startBosses = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        BossSyncManager.Update();
#if COOP_DEBUG_TOOLS
        CoopFrameTiming.Bosses.Add(startBosses);
#endif
        BossWaitPromptManager.Update();
        WorldResetManager.Update();
        BreakableSyncManager.UpdateRewards();

        MapManager.Update();
        NotificationManager.Update();
        PingManager.OnUpdate();
        if (CurrentlyInLevel)
        {
            bool observing = SpectatorCameraManager.IsViewingOtherRoom;
            if (!observing)
                MainPlayerManager.Update();
            OtherPlayerManager.Update();
            SpectatorCameraManager.Update();
            if (!observing && !NetworkManager.IsArriving)
                ProgressManager.Update();
        }

        NetworkManager.SendQueue();
#if COOP_DEBUG_TOOLS
        CoopFrameTiming.Report();
#endif
    }

    // TEMP: only called by Network manager to store name/team right now
    public void SetPlayerData(string player, byte team)
    {
        if (PlayerTeam != team)
            MultiFloorElevatorSync.ClearRoom();
        PlayerName = player;
        PlayerTeam = team;
    }

    // Refresh players' nametags & map icons when someone changed teams
    public void RefreshPlayerColors()
    {
        OtherPlayerManager.RefreshNametagColors();
        MapManager.QueueMapUpdate();
    }

    // Send more player info after successful connection or display notification
    private void OnConnect(bool success, RefusalType refusal)
    {
        if (!success)
        {
            string reason = refusal switch
            {
                RefusalType.Connection => "refcon",
                RefusalType.Protocol => "refpro",
                RefusalType.DuplicateIp => "refipa",
                RefusalType.DuplicateName => "refnam",
                RefusalType.Password => "refpas",
                RefusalType.PlayerLimit => "refmax",
                RefusalType.Banned => "refban",
                _ => "refunk",
            };

            NotificationManager.DisplayNotification($"{NotificationText.English("refuse")}: {NotificationText.English(reason)}");
            return;
        }

        if (!_coOpBackgroundSettingActive)
        {
            _runInBackgroundBeforeCoop = Application.runInBackground;
            _coOpBackgroundSettingActive = true;
        }
        Application.runInBackground = true;
        ModLog.Info("Keeping Blasphemous active in the background for co-op networking");

        // Send all initial data
        NetworkManager.SendSkin(Core.ColorPaletteManager.GetCurrentColorPaletteId());
        NetworkManager.SendTeam(PlayerTeam);
        PlayerNameColors.RequestPreferred();

        // If already in game, send enter scene data & game progress
        if (CurrentlyInLevel)
        {
            MainPlayerManager.SendAllLocationData();
            NetworkManager.SendEnterScene(Core.LevelManager.currentLevel.LevelName);
            RemotePlayerHitboxSync.SendLocal(force: true);
            SessionMapMarks.OpenHostSlot();
            ProgressManager.SendAllProgress();
        }

        NotificationManager.DisplayNotification(NotificationText.English("con"));
    }

    // Whenever you receive a stat upgrade, it needs to check if you are in the same room as the player who sent it.
    // If so, you can no longer obtain stat upgrades in the same room
    public void ProcessRecievedStat(string playerName, ProgressUpdate progress)
    {
        if (progress.IsSnapshot || playerName == "*")
            return;
        PlayerStatus player = OtherPlayerManager.FindConnectedPlayer(playerName);
        if (player == null)
            return;

        if (!CurrentlyInLevel || RandomizerMode || progress.Type != ProgressType.PlayerStat || Core.LevelManager.currentLevel.LevelName != player.CurrentScene)
            return;

        if (progress.Id == "LIFE" || progress.Id == "FERVOUR" || progress.Id == "STRENGTH" || progress.Id == "MEACULPA")
        {
            CanObtainStatUpgrades = false;
            ModLog.Warn("Received stat upgrade from player in the same room!");
        }
    }

    /// <summary>
    /// Save list of interacted persistent objects
    /// </summary>
    public MultiplayerSlotData SaveSlot()
    {
        return new MultiplayerSlotData()
        {
            InteractedPersistenceObjects = GuestWorldBaseline.PersonalInteractedForSave() ??
                ProgressManager.SaveInteractedObjects()
        };
    }

    /// <summary>
    /// Load list of interacted persistent objects
    /// </summary>
    public void LoadSlot(MultiplayerSlotData data)
    {
        EndSessionForSaveChange();
        ProgressManager.LoadInteractedObjects(data.InteractedPersistenceObjects);
    }

    /// <summary>
    /// Reset list of interacted persistent objects
    /// </summary>
    public void ResetSlot()
    {
        EndSessionForSaveChange();
        ProgressManager.ClearInteractedObjects();
    }

    /// <summary>
    /// Save last connection info
    /// </summary>
    public MultiplayerGlobalData SaveGlobal()
    {
        return new MultiplayerGlobalData()
        {
            LastConnection = LastConnectionInfo
        };
    }

    /// <summary>
    /// Load last connection info
    /// </summary>
    public void LoadGlobal(MultiplayerGlobalData data)
    {
        LastConnectionInfo = data.LastConnection;
    }
}
