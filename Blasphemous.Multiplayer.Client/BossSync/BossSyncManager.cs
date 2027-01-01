using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Common;
using Gameplay.GameControllers.Bosses.BossFight;
using Gameplay.GameControllers.Bosses.ElderBrother;
using Gameplay.GameControllers.Bosses.EcclesiaBros.Perpetua;
using Gameplay.GameControllers.Bosses.Isidora;
using Gameplay.GameControllers.Bosses;
using Gameplay.GameControllers.Bosses.TresAngustias;
using Gameplay.GameControllers.Entities;
using Gameplay.GameControllers.Enemies.Framework.Damage;
using Framework.Managers;
using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.BossSync
{
    /// <summary>
    /// Starts matching local boss fights and mirrors the host boss transform and animation.
    /// </summary>
    public class BossSyncManager
    {
        private static readonly FieldInfo WardenFinalHitSound =
            AccessTools.Field(typeof(ElderBrother), "finalHit");
        private readonly HashSet<string> _announcedFights = new();
        private readonly HashSet<string> _announcedIntros = new();
        private readonly HashSet<string> _playedGuestIntros = new();
        private readonly HashSet<string> _announcedBossBlockSignals = new();
        private readonly HashSet<string> _receivedBossBlockSignals = new();
        private readonly Dictionary<string, PendingBossIntro> _pendingBossIntros = new();
        private readonly Dictionary<string, PendingHostIntro> _pendingHostIntros = new();
        private sealed class HeldNativeStart
        {
            internal BossFightManager Fight;
            internal bool ShowLifeBar;
        }
        private readonly Dictionary<string, HeldNativeStart> _heldNativeStarts = new();
        private readonly Dictionary<string, string> _nativePresentationTokens = new();
        private readonly HashSet<string> _guestNativePresentations = new();
        private readonly Dictionary<string, string> _pendingNativePresentations = new();
        private float _nextPresentationRetry;
        private readonly Dictionary<string, string> _nativeArenaStarts = new();
        private readonly HashSet<string> _replayedArenaStarts = new();
        private readonly Dictionary<string, ArenaReadiness> _arenaReadiness = new();
        private readonly HashSet<BossFightManager> _committedNativeArenas = new();
        internal const float ArenaGatherRadius = 7f;
        private const float ArenaGatherSeconds = 1.25f;
        private readonly Dictionary<string, float> _heldHostIntroReleasedAt = new();
        private const float CombatRecoveryDelay = 5f;
        private readonly Dictionary<string, string> _hostIntroTriggers = new();
        private readonly HashSet<string> _hostAuthorizedGuestFights = new();
        private readonly HashSet<string> _pendingGuestFightStarts = new();
        private readonly Dictionary<string, float> _pendingBossRequests = new();
        private readonly Dictionary<string, Queue<PendingDamage>> _pendingChoreographyDamage = new();
        private readonly Dictionary<string, BossTargetCycle> _bossTargetCycles = new();
        private readonly List<AttackArea> _childAttackAreas = new();
        private readonly List<BossPlayerAwareness> _bossAwareness = new();
        private bool _applyingRemoteDamage;
        private bool _applyingRemoteFightStart;
        private bool _applyingIncomingBossHit;
        internal const string BossHitRequestPrefix = "boss-hit:";
        private bool _playingRemoteIntro;
        private float _nextStateSendTime;
        private bool _hostHasActiveBossFight;

        private bool _playingHostAction;
        private bool _guestWardenIntroReleased;
        private float _nextIntroRecovery;
        private readonly Dictionary<string, float> _guestCombatWaitSince = new();

        public bool GuestHasHostCombatSignal
        {
            get
            {
                if (Main.Multiplayer.SteamSessionManager.IsHost) return false;
                string prefix = GetCurrentScene() + "|";
                foreach (string key in _hostAuthorizedGuestFights)
                    if (key.StartsWith(prefix, StringComparison.Ordinal)) return true;
                return false;
            }
        }
        public bool AllowElderAction(Gameplay.GameControllers.Bosses.ElderBrother.ElderBrotherBehaviour behaviour,
            Gameplay.GameControllers.Bosses.ElderBrother.ElderBrotherBehaviour.ELDER_BROTHER_ATTACKS action, bool option)
        {
            if (!Main.Multiplayer.NetworkManager.IsConnected || _playingHostAction || behaviour.ElderBrother == null)
                return true;
            string scene = GetCurrentScene();
            string id = GetBossId(behaviour.ElderBrother);
            BossFightManager fight = FindFight(scene, id);
            if (fight == null || !fight.IsFightStarted) return true;
            if (!Main.Multiplayer.SteamSessionManager.IsHost) return false;
            WardenJumpSync.Begin(scene, id, behaviour, action, host: true);
            Main.Multiplayer.NetworkManager.SendElderAction(scene, id, (byte)action, option);
            ModLog.Info($"Elder action sent: {action}");
            return true;
        }

        public void PlayElderAction(string scene, string id, byte value, bool option)
        {
            var fight = FindFight(scene, id);
            var boss = fight?.Boss as Gameplay.GameControllers.Bosses.ElderBrother.ElderBrother;
            if (boss?.Behaviour == null || !fight.IsFightStarted) return;
            var action = (Gameplay.GameControllers.Bosses.ElderBrother.ElderBrotherBehaviour.ELDER_BROTHER_ATTACKS)value;
            if (!Enum.IsDefined(action.GetType(), action)) return;
            try
            {
                _playingHostAction = true;
#if COOP_DEBUG_TOOLS
                long launchStart = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
                WardenJumpSync.Begin(scene, id, boss.Behaviour, action, host: false);
                boss.Behaviour.LaunchAction(action, option);
#if COOP_DEBUG_TOOLS
                CoopFrameTiming.WatchElder(action.ToString(), launchStart);
#endif
                ModLog.Info($"Elder action replayed: {action}");
            }
            finally { _playingHostAction = false; }
        }

        public bool IsApplyingRemoteDamage => _applyingRemoteDamage;
        public bool HasActiveHostBossFight => _hostHasActiveBossFight;

        internal bool HasHeldTransition => NativeBossArenaSync.HasHeldTransition ||
            _pendingHostIntros.Count != 0 || _heldNativeStarts.Count != 0 || _pendingBossIntros.Count != 0;

        public bool HasStartedBossPresentationInCurrentScene
        {
            get
            {
                string prefix = GetCurrentScene() + "|";
                foreach (string key in _nativePresentationTokens.Keys)
                    if (key.StartsWith(prefix, StringComparison.Ordinal))
                        return true;
                foreach (string key in _announcedIntros)
                {
                    if (key.StartsWith(prefix, StringComparison.Ordinal))
                        return true;
                }
                foreach (string key in _playedGuestIntros)
                {
                    if (key.StartsWith(prefix, StringComparison.Ordinal))
                        return true;
                }
                foreach (string key in _guestNativePresentations)
                    if (key.StartsWith(prefix, StringComparison.Ordinal))
                        return true;
                return false;
            }
        }

        public bool HasLivingBossFight
        {
            get
            {
                string scene = GetCurrentScene();
                foreach (BossFightManager fight in BossSceneIndex.Fights(GetCurrentScene()))
                {
                    if (fight == null || !fight.gameObject.activeInHierarchy) continue;
                    Enemy boss = fight != null ? fight.Boss : null;
                    if (boss != null && IsFightInRoom(fight, scene) && fight.IsFightStarted &&
                        !boss.Dead && boss.CurrentLife > 0)
                        return true;
                }
                return false;
            }
        }

        public bool OnBossBlockEnabling()
        {
            if (!Main.Multiplayer.NetworkManager.IsConnected || _playingRemoteIntro || _applyingRemoteFightStart)
                return true;

            if (IsDefeatedWardenRoom(GetCurrentScene()))
                return false;

            Entity localPlayer = Core.Logic?.Penitent;
            BossFightManager fight = localPlayer != null ? FindNearestFight(localPlayer.transform.position) : null;
            if (fight?.Boss == null)
                return true;

            string scene = GetCurrentScene();
            string bossId = GetBossId(fight.Boss);
            if (string.IsNullOrEmpty(scene) || string.IsNullOrEmpty(bossId))
                return true;

            string key = MakeKey(scene, bossId);
            if (Main.Multiplayer.SteamSessionManager.IsHost)
            {
                if (!CanStartArena(fight))
                {
                    ModLog.Info($"Held host BossBlock for boss {bossId} until the party enters {scene}");
                    return false;
                }

                if (_announcedBossBlockSignals.Add(key))
                {
                    Main.Multiplayer.NetworkManager.SendBossBlockStart(scene, bossId);
                    ModLog.Info($"Broadcast host BossBlock start for boss {bossId}");
                }
                return true;
            }

            if (_guestNativePresentations.Contains(key) ||
                (BossChoreographySync.Covers(fight.Boss) && HasPlayedGuestIntro(scene, bossId)))
                return !fight.IsFightStarted || IsChoreographyPresenting(fight);

            if (!_receivedBossBlockSignals.Contains(key))
            {
                if (!_hostAuthorizedGuestFights.Contains(key))
                    RequestHostStart(key, scene, bossId);
            }
            // Keep the guest's independent proximity trigger from starting the intro.
            return false;
        }

        public bool ShouldBlockBossRespawn() =>
            Main.Multiplayer.NetworkManager.IsConnected &&
            !Main.Multiplayer.WorldResetManager.PartyWipeConfirmed &&
            Main.Multiplayer.WorldResetManager.HasConnectedTeammate() &&
            HasLivingBossFight;

        internal bool ShouldAutomaticallyRespawnAfterBossWipe() =>
            Main.Multiplayer.NetworkManager.IsConnected &&
            Main.Multiplayer.WorldResetManager.PartyWipeConfirmed &&
            HasLivingBossFight;

        public void ClearHostBossBlockAfterFightStart(BossFightManager fight)
        {
            if (fight == null || !fight.IsFightStarted ||
                !Main.Multiplayer.NetworkManager.IsConnected ||
                (!Main.Multiplayer.SteamSessionManager.IsHost && !TenPiedadSync.IsEncounter(fight)))
                return;

            if (BossChoreographySync.Covers(fight.Boss) ||
                (fight.Boss is Gameplay.GameControllers.Bosses.BurntFace.BurntFace && BurntFaceSync.IntroRunning))
                return;
            Core.Input.SetBlocker("BossBlock", false);
            ModLog.Info($"Cleared BossBlock after official fight start for {GetBossId(fight.Boss)}");
        }

        public bool ShouldIgnoreLocalBossDamage(Hit hit)
        {
            if (_applyingIncomingBossHit || !Main.Multiplayer.NetworkManager.IsConnected ||
                Main.Multiplayer.SteamSessionManager.IsHost || hit.AttackingEntity == null)
                return false;

            return IsCurrentBoss(ResolveAttackOwner(hit.AttackingEntity));
        }

        internal static Entity ResolveAttackOwner(GameObject source)
        {
            Entity attacker = source != null ? source.GetComponentInParent<Entity>() : null;
            attacker = (Entity)ExpositoWurmSync.DamageOwner(attacker, source) ?? attacker;
            attacker = (Entity)BurntFaceSync.DamageOwner(attacker, source) ?? attacker;
            attacker = (Entity)ThreeAnguishesSync.DamageOwner(attacker, source) ?? attacker;
            attacker = (Entity)TenPiedadSync.DamageOwner(attacker, source) ?? attacker;
            return BossChoreographySync.DamageOwner(attacker, source);
        }

        public bool IsCurrentBoss(Entity entity)
        {
            if (entity == null || !Main.Multiplayer.NetworkManager.IsConnected)
                return false;

            foreach (BossFightManager fight in BossSceneIndex.Fights(GetCurrentScene()))
            {
                if (fight == null || !fight.gameObject.activeInHierarchy) continue;
                if (IsFightInRoom(fight, GetCurrentScene()) && fight.Boss == entity)
                    return true;
            }
            return false;
        }

        public void Update()
        {
            if (!Main.Multiplayer.CurrentlyInLevel || !Main.Multiplayer.NetworkManager.IsConnected)
                return;

            string scene = GetCurrentScene();
            if (string.IsNullOrEmpty(scene))
                return;

            BossPlayback.Tick();
            BossFightManager[] fights = BossSceneIndex.Fights(scene);
            bool hostHasActiveBossFight = false;
            foreach (BossFightManager fight in fights)
            {
                if (fight == null || !fight.gameObject.activeInHierarchy) continue;
                Enemy boss = fight.Boss;
                if (boss == null || !IsFightInRoom(fight, scene))
                    continue;

                PontiffSync.Update(fight);
                AmanecidaSync.UpdateBeforeCombat(fight);
                if (!fight.IsFightStarted)
                {
                    if (Main.Multiplayer.SteamSessionManager.IsHost &&
                        (TenPiedadSync.IsEncounter(fight) || ThreeAnguishesSync.IsEncounter(fight)))
                        NativeBossArenaSync.TryStartGroupEntrance(this, fight);
                    continue;
                }

                hostHasActiveBossFight |= Main.Multiplayer.SteamSessionManager.IsHost;
                IsidoraSync.UpdateIntroduction(fight);
                BossNativePresentation.ReleaseControlsAfterIntro(boss);

                string bossId = GetBossId(boss);
                if (string.IsNullOrEmpty(bossId))
                    continue;

                string key = MakeKey(scene, bossId);
                if (Main.Multiplayer.SteamSessionManager.IsHost)
                {
                    IncludeRemotePlayersInBossHitMasks(boss);
                    if (BossChoreographySync.Covers(boss))
                        BossChoreographySync.RequestRoomAuthority(scene, bossId);
                }
                else if (BossChoreographySync.Covers(boss) && !IsChoreographyPresenting(fight) &&
                    AmanecidaSync.ApplyArenaState(bossId, fight))
                {
                    ApplyPendingChoreographyDamage(scene, bossId);
                    if (!EsdrasSync.IsEncounter(fight) || BossChoreographySync.GetPartner(boss)?.gameObject.activeInHierarchy == true)
                        ApplyPendingChoreographyDamage(scene, GetPartnerId(bossId));
                    BossChoreographySync.PlayPending(bossId, fight);
                }

                if (Main.Multiplayer.SteamSessionManager.IsHost && _announcedFights.Add(key))
                {
                    SendNativeArena(scene, bossId);
                    Main.Multiplayer.NetworkManager.SendBossFightStart(scene, bossId);
                }

                if (TenPiedadSync.IsEncounter(fight))
                {
                    if (!NativeBossArenaSync.TenPiedadCombatReady)
                        continue;
                    TenPiedadSync.UpdateGuestReady(fight);
                }

                if (Main.Multiplayer.SteamSessionManager.IsHost && !IsChoreographyPresenting(fight))
                {
                    SetBossTarget(key, boss);
                    if (BossChoreographySync.GetPartner(boss) is Enemy partner && partner != null)
                        partner.Target = boss.Target;
                    if (boss is Isidora isidora)
                        IsidoraSync.ResumeOpeningAttack(isidora);
                    PontiffSync.ResumeAttacks(fight);
                    CrisantaSync.ResumeAttacks(fight);
                }

                if (Main.Multiplayer.SteamSessionManager.IsHost && Time.unscaledTime >= _nextStateSendTime &&
                    !IsChoreographyPresenting(fight))
                {
                    SendState(scene, bossId, boss);
                    if (boss is Gameplay.GameControllers.Bosses.Amanecidas.Amanecidas amanecida)
                        AmanecidaSync.SendArenaState(scene, bossId, amanecida);
                    Enemy partner = BossChoreographySync.GetPartner(boss);
                    if (partner != null)
                        SendState(scene, GetPartnerId(bossId), partner);
                    foreach (var part in BossChoreographySync.GetParts(boss))
                        SendPartState(scene, bossId, part);
                    var baby = ExpositoGrabSync.GetBaby(boss);
                    if (baby != null && baby.isActiveAndEnabled)
                        SendPartState(scene, bossId, new BossChoreographySync.BossPart(ExpositoGrabSync.BabyPoseSuffix, baby.transform, null));
                }

                if (boss is Gameplay.GameControllers.Bosses.BlindBaby.WickerWurm wurm &&
                    Main.Multiplayer.SteamSessionManager.IsHost)
                    ExpositoWurmSync.Update(wurm);
                if (boss is Gameplay.GameControllers.Bosses.BurntFace.BurntFace face &&
                    Main.Multiplayer.SteamSessionManager.IsHost)
                    BurntFaceSync.Update(face);
                if (boss is TresAngustiasMaster anguishes)
                    ThreeAnguishesSync.Update(anguishes);
            }

            if (Main.Multiplayer.SteamSessionManager.IsHost)
            {
                _hostHasActiveBossFight = hostHasActiveBossFight;
                foreach (Players.OtherPlayerScript player in Main.Multiplayer.OtherPlayerManager.AllActivePlayers)
                    player?.SetBossTargetEnabled(hostHasActiveBossFight || EnemySync.HasAuthoritativeTargets);
            }

            if (Main.Multiplayer.SteamSessionManager.IsHost && Time.unscaledTime >= _nextStateSendTime)
                _nextStateSendTime = BossPlayback.NextCapture(_nextStateSendTime, Time.unscaledTime, StateSendInterval);

            BossReadiness.UpdatePending();
            NativeBossArenaSync.UpdatePending();
            BossNativeAttackEffects.UpdatePending();
            CrisantaSync.UpdatePendingStarts();
            ExpositoGrabSync.UpdateExecution();
            IsidoraSync.UpdateEffects();
            if (!Main.Multiplayer.SteamSessionManager.IsHost)
            {
                RetryBossPresentations(scene);
                CrisantaEndingSync.Update();
                if (BossPlayback.Count > 0 || _pendingBossRequests.Count > 0 || _pendingGuestFightStarts.Count > 0)
                    ApplyRemoteStates(scene, BossSceneIndex.Fights(scene));
            }
            else
            {
                ProcessPendingHostIntros(scene);
            }
            ProcessHeldNativeStarts(scene);
            MelquiadesSync.UpdateEffects();
        }

        public void ResetForSceneChange()
        {
            BossSceneIndex.Reset();
            _hostHasActiveBossFight = false;
            _announcedFights.Clear();
            _announcedIntros.Clear();
            _playedGuestIntros.Clear();
            _announcedBossBlockSignals.Clear();
            _receivedBossBlockSignals.Clear();
            _pendingBossIntros.Clear();
            _pendingHostIntros.Clear();
            _heldNativeStarts.Clear();
            _nativePresentationTokens.Clear();
            _guestNativePresentations.Clear();
            _pendingNativePresentations.Clear();
            _nextPresentationRetry = 0f;
            _nativeArenaStarts.Clear();
            _replayedArenaStarts.Clear();
            _arenaReadiness.Clear();
            _committedNativeArenas.Clear();
            BossReadiness.ClearRoom();
            NativeBossArenaSync.ClearRoom();
            BossNativePresentation.ClearRoom();
            AmanecidaSync.ClearRoom();
            BossChoreographySync.ClearRoom();
            ExpositoGrabSync.ClearRoom();
            BurntFaceSync.ClearRoom();
            ThreeAnguishesSync.ClearRoom();
            TenPiedadSync.ClearRoom();
            _heldHostIntroReleasedAt.Clear();
            _hostIntroTriggers.Clear();
            _hostAuthorizedGuestFights.Clear();
            _guestCombatWaitSince.Clear();
            WardenJumpSync.Clear();
            _guestWardenIntroReleased = false;
            _nextIntroRecovery = 0;
            _pendingGuestFightStarts.Clear();
            _pendingBossRequests.Clear();
            BossPlayback.Reset();
            _pendingChoreographyDamage.Clear();
            CrisantaSync.ClearRoom();
            MelquiadesSync.ClearRoom();
            SierpesSync.ClearRoom();
            PontiffSync.ClearRoom();
            EsdrasSync.ClearRoom();
            IsidoraSync.ClearRoom();
            CrisantaEndingSync.ClearRoom();
            _bossTargetCycles.Clear();
            _childAttackAreas.Clear();
            _bossAwareness.Clear();
            _nextStateSendTime = 0;
        }

        internal void OnGuestWardenIntroReleased()
        {
            if (Main.Multiplayer.NetworkManager.IsConnected && !Main.Multiplayer.SteamSessionManager.IsHost)
                _guestWardenIntroReleased = true;
        }

        public void ReceiveBossFightStart(string playerName, string scene, string bossId)
        {
            if (playerName == Main.Multiplayer.PlayerName || scene != GetCurrentScene())
                return;

            if (Main.Multiplayer.SteamSessionManager.IsHost)
                return;

            string key = MakeKey(scene, bossId);
            _pendingBossRequests.Remove(key);
            _hostAuthorizedGuestFights.Add(key);
            NativeBossArenaSync.UpdatePending();
            Main.Multiplayer.NotificationManager.HideBossWaitNotification();
            BossFightManager fight = FindFight(scene, bossId);
            if (fight == null)
            {
                _pendingGuestFightStarts.Add(key);
                ModLog.Warn($"Host started boss {bossId}, but its local fight manager was not found in {scene}");
                return;
            }

            if (fight.IsFightStarted || FightIsDefeated(fight, scene, bossId))
            {
                _pendingGuestFightStarts.Remove(key);
                return;
            }

            if (fight.Boss is Gameplay.GameControllers.Bosses.ElderBrother.ElderBrother)
            {
                ModLog.Info($"Guest is waiting for the Elder Brother intro to start combat locally: {bossId}");
                return;
            }

            if (_pendingBossIntros.ContainsKey(key))
            {
                _pendingGuestFightStarts.Add(key);
                return;
            }
            StartLocalBossFightFromHost(fight, playerName, scene, bossId);
        }

        private void StartLocalBossFightFromHost(BossFightManager fight, string playerName, string scene, string bossId)
        {
            if (fight == null || fight.IsFightStarted || FightIsDefeated(fight, scene, bossId))
            {
                _pendingGuestFightStarts.Remove(MakeKey(scene, bossId));
                return;
            }
            string key = MakeKey(scene, bossId);
            if (CrisantaSync.IsEncounter(fight))
            {
                StartChoreographedCombat(fight, scene, bossId, key);
                return;
            }
            if (WaitForNativeArenaStart(fight))
                return;

            if (BossChoreographySync.Covers(fight.Boss))
            {
                StartChoreographedCombat(fight, scene, bossId, key);
                return;
            }
            _pendingGuestFightStarts.Remove(key);
            _announcedFights.Add(key);

            try
            {
                _applyingRemoteFightStart = true;
                if (fight.Boss is not ElderBrother &&
                    _nativeArenaStarts.TryGetValue(key, out string arena) && _replayedArenaStarts.Add(key) &&
                    NativeBossArenaSync.TryReplay(fight, scene, arena))
                {
                    ModLog.Info($"[CoopBoss] Replayed native arena for {bossId} in {scene}");
                    if (!fight.IsFightStarted)
                        _guestCombatWaitSince[key] = Time.unscaledTime;
                    return;
                }
                fight.StartBossFight();
                ModLog.Info($"Started local boss fight {bossId} from {playerName}");
            }
            catch (Exception exception)
            {
                ModLog.Error($"Failed to start local boss fight {bossId}: {exception.Message}");
            }
            finally
            {
                _applyingRemoteFightStart = false;
            }
        }

        private void StartChoreographedCombat(BossFightManager fight, string scene, string bossId, string key)
        {
            _pendingGuestFightStarts.Add(key);
            if (PontiffSync.IsEncounter(fight))
                return;
            if (CrisantaSync.IsEncounter(fight))
            {
                if (HasHostCombatAuthorization(fight) && CrisantaSync.HasSentCombatReady(fight) &&
                    _nativeArenaStarts.TryGetValue(key, out string crisantaToken) && !_replayedArenaStarts.Contains(key) &&
                    NativeBossArenaSync.TryReplay(fight, scene, crisantaToken))
                    _replayedArenaStarts.Add(key);
                return;
            }
            if (EsdrasSync.IsEncounter(fight) || IsidoraSync.IsEncounter(fight) || _pendingNativePresentations.ContainsKey(key) ||
                _pendingBossIntros.ContainsKey(key) || IsChoreographyPresenting(fight))
                return;

            bool beganPresentation = HasGuestChoreographyStart(fight);
            bool finishedPresentation = BossNativePresentation.HasFinished(fight.Boss);
            if (beganPresentation && !finishedPresentation)
                return;

            // PlayMaker can combine combat with arena setup. When the guest has
            // played a scripted intro, wait for its real completion before replaying.
            if (_nativeArenaStarts.TryGetValue(key, out string token))
            {
                if (!_replayedArenaStarts.Contains(key) && NativeBossArenaSync.TryReplay(fight, scene, token))
                    _replayedArenaStarts.Add(key);
                return;
            }
            if (finishedPresentation)
            {
                if (fight.Boss is Gameplay.GameControllers.Bosses.Amanecidas.Amanecidas &&
                    fight.GetComponent<AmanecidasFightSpawner>() is AmanecidasFightSpawner spawner)
                    spawner.StartAmanecidaFight();
                else
                    fight.StartBossFight();
                return;
            }
            RequestMissingPresentation(fight);
        }

        internal bool IsChoreographyPresenting(BossFightManager fight) =>
            fight?.Boss != null && BossChoreographySync.Covers(fight.Boss) &&
            (BossNativePresentation.IsPlaying(fight.Boss) || IsidoraSync.IsWaitingForIntroduction(fight) ||
             PontiffSync.IsWaitingForCombat(fight));

        internal void RequestMissingPresentation(BossFightManager fight)
        {
            if (fight?.Boss == null || fight.IsFightStarted || HasGuestNativePresentation(fight))
                return;
            string scene = GetCurrentScene();
            string id = GetBossId(fight.Boss);
            string key = MakeKey(scene, id);
            if (_pendingBossRequests.TryGetValue(key, out float sent) && Time.unscaledTime - sent < 2f)
                return;
            _pendingBossRequests[key] = Time.unscaledTime;
            Main.Multiplayer.NetworkManager.SendBossFightRequest(scene, id);
        }

        private bool WaitForNativeArenaStart(BossFightManager fight)
        {
            if (!NativeBossArenaSync.UsesNativePresentation(fight) || fight.IsFightStarted)
                return false;
            RequestMissingPresentation(fight);
            return true;
        }

        private bool HasPlayedGuestIntro(string scene, string bossId)
        {
            string prefix = MakeKey(scene, bossId) + "|";
            foreach (string key in _playedGuestIntros)
            {
                if (key.StartsWith(prefix, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        private bool HasAnnouncedBossIntro(string scene, string bossId)
        {
            string prefix = MakeKey(scene, bossId) + "|";
            foreach (string key in _announcedIntros)
            {
                if (key.StartsWith(prefix, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        public bool InterceptBossIntro(Component introComponent, string triggerId)
        {
            if (!Main.Multiplayer.NetworkManager.IsConnected)
                return true;

            string room = GetCurrentScene();
            if (IsDefeatedWardenRoom(room))
                return false;

            bool crisantaIntro = CrisantaSync.IsRoom(room) &&
                introComponent is Gameplay.GameControllers.Bosses.Crisanta.CrisantaBehaviour;
            if (_playingRemoteIntro && !crisantaIntro)
                return true;

            Entity resolved = ResolveBossForIntro(introComponent);
            var encounter = resolved != null ? FindFight(room, GetBossId(resolved)) : null;

            if (crisantaIntro)
            {
                if (!CrisantaSync.IsEncounter(encounter))
                    return false;
                if (Main.Multiplayer.SteamSessionManager.IsHost)
                    return _committedNativeArenas.Contains(encounter) && CrisantaSync.BeginLocalIntro(encounter);
                if (HasGuestNativePresentation(encounter))
                    return CrisantaSync.BeginLocalIntro(encounter);
                RequestMissingPresentation(encounter);
                return false;
            }
            if (encounter == null)
                return true;

            if ((ThreeAnguishesSync.IsEncounter(encounter) || MelquiadesSync.IsEncounter(encounter) ||
                EsdrasSync.IsEncounter(encounter) || IsidoraSync.IsEncounter(encounter) || PontiffSync.IsEncounter(encounter)) &&
                Main.Multiplayer.SteamSessionManager.IsHost &&
                !_committedNativeArenas.Contains(encounter))
                return false;

            if (BossChoreographySync.Covers(encounter.Boss) &&
                introComponent is Gameplay.GameControllers.Bosses.EcclesiaBros.Perpetua.PerpetuaBehaviour)
                return true; // Esdras' native summon owns the partner's entrance.

            if (!Main.Multiplayer.SteamSessionManager.IsHost)
            {
                string requestedBossId = GetBossId(resolved);
                string requestedKey = MakeKey(room, requestedBossId);
                if (_guestNativePresentations.Contains(requestedKey))
                {
                    if (!_playedGuestIntros.Add(requestedKey + "|" + triggerId))
                        return false;
                    BossNativePresentation.ReleaseArena(encounter);
                    return true;
                }

                ModLog.Info($"Suppressed guest-side boss intro {triggerId}; waiting for host intro start");
                if (!string.IsNullOrEmpty(room) && !string.IsNullOrEmpty(requestedBossId))
                    RequestHostStart(requestedKey, room, requestedBossId);
                return false;
            }

            Entity boss = resolved;
            string scene = room;
            string bossId = GetBossId(boss);
            if (string.IsNullOrEmpty(scene) || string.IsNullOrEmpty(bossId))
                return true;

            string bossKey = MakeKey(scene, bossId);
            string key = bossKey + "|" + triggerId;
            if (BossChoreographySync.Covers(encounter.Boss))
                BossChoreographySync.RequestRoomAuthority(scene, bossId);
            if (!CanStartArena(encounter))
            {
                int separator = triggerId.LastIndexOf('|');
                MethodInfo method = separator >= 0 && separator < triggerId.Length - 1
                    ? AccessTools.Method(introComponent.GetType(), triggerId.Substring(separator + 1))
                    : null;
                if (method == null)
                {
                    ModLog.Error($"Could not hold boss intro {triggerId}; the host party is not in scene {scene}");
                    return false;
                }

                _pendingHostIntros[bossKey] = new PendingHostIntro(introComponent, method, triggerId, bossId, scene);
                ModLog.Info($"Held host intro for boss {bossId} until the party enters {scene}");
                return false;
            }

            if (BossChoreographySync.Covers(encounter.Boss))
            {
                if (_announcedIntros.Contains(key))
                    return false;
                BossNativePresentation.ReleaseArena(encounter);
            }
            if (_announcedIntros.Add(key))
            {
                _hostIntroTriggers[bossKey] = triggerId;
                if (_announcedBossBlockSignals.Add(bossKey))
                    Main.Multiplayer.NetworkManager.SendBossBlockStart(scene, bossId);
                Main.Multiplayer.NetworkManager.SendBossIntroStart(scene, bossId, triggerId);
                ModLog.Info($"Broadcast boss intro start for {bossId} in {scene} via {triggerId}");
            }
            return true;
        }

        internal bool CanStartArena(BossFightManager fight)
        {
            if (_applyingRemoteFightStart || _playingRemoteIntro)
                return true;
            string scene = GetCurrentScene();
            if (!IsFightInRoom(fight, scene) || fight.Boss == null)
                return true;
            string key = MakeKey(scene, GetBossId(fight.Boss));
            if (fight.IsFightStarted)
                return true;
            if (!Main.Multiplayer.SteamSessionManager.IsHost)
                return _hostAuthorizedGuestFights.Contains(key);
            if (_committedNativeArenas.Contains(fight))
                return true;
            if (CrisantaSync.IsEncounter(fight) && fight.Boss is Gameplay.GameControllers.Bosses.Crisanta.Crisanta crisanta &&
                crisanta.IsCrisantaRedux && _committedNativeArenas.Contains(CrisantaSync.FindFight(redux: false)))
                return true;

            var local = Core.Logic?.Penitent;
            if (!Main.Multiplayer.CurrentlyInLevel || local == null || local.Dead)
                return false;
            if (!_arenaReadiness.TryGetValue(key, out var readiness))
            {
                readiness = new ArenaReadiness { Entrance = local.transform.position };
                foreach (var awareness in fight.Boss.GetComponentsInChildren<BossPlayerAwareness>(true))
                {
                    if (awareness.awarenessAreas == null)
                        continue;
                    foreach (var area in awareness.awarenessAreas)
                        if (area?.area != null && area.area.enabled &&
                            (area.area.OverlapPoint(readiness.Entrance) ||
                             area.area.OverlapPoint(readiness.Entrance + Vector2.up * 0.55f)))
                            readiness.NativeArea = area.area;
                }
                _arenaReadiness.Add(key, readiness);
            }

            bool gathered = PartyIsAtArena(scene, readiness);
            // Ask while the group is inside, in parallel with the stability interval.
            bool confirmed = readiness.ReadySince < 0f ||
                BossReadiness.Check(fight, BossReadyStage.Entrance);
            return gathered && confirmed;
        }

        internal void SetNativeArenaEntrance(BossFightManager fight, Collider2D trigger, Rect? gatherArea = null,
            bool wholeRoom = false)
        {
            if ((!wholeRoom && !gatherArea.HasValue && (trigger == null || !trigger.isTrigger)) ||
                _committedNativeArenas.Contains(fight))
                return;
            string key = MakeKey(GetCurrentScene(), GetBossId(fight.Boss));
            if (!_arenaReadiness.TryGetValue(key, out var readiness) || readiness.RequiredTrigger != trigger ||
                !Nullable.Equals(readiness.GatherArea, gatherArea) || readiness.WholeRoom != wholeRoom)
            {
                _arenaReadiness[key] = new ArenaReadiness
                {
                    RequiredTrigger = trigger,
                    GatherArea = gatherArea,
                    WholeRoom = wholeRoom
                };
            }
        }

        // PlayMaker may disable its one-shot trigger before the held state resumes.
        // Keep the actual footprint of an axis-aligned box for this attempt only.
        private static Rect? CaptureEntranceBox(Collider2D trigger)
        {
            if (trigger is not BoxCollider2D box || Mathf.Abs(box.transform.up.y) <= 0.9999f)
                return null;
            Vector2 center = box.transform.TransformPoint(box.offset);
            Vector2 scale = box.transform.lossyScale;
            Vector2 size = new Vector2(Mathf.Abs(scale.x * box.size.x), Mathf.Abs(scale.y * box.size.y));
            if (size.x <= 0f || size.y <= 0f) return null;
            return new Rect(center.x - size.x * 0.5f, center.y - size.y * 0.5f, size.x, size.y);
        }

        internal void CommitNativeArena(BossFightManager fight)
        {
            if (_committedNativeArenas.Add(fight))
                ModLog.Info(TenPiedadSync.IsEncounter(fight) || ThreeAnguishesSync.IsEncounter(fight)
                    ? $"[CoopBoss] Party ready inside the arena for {GetBossId(fight.Boss)}"
                    : $"[CoopBoss] Party entered the start trigger for {GetBossId(fight.Boss)}");
        }

        internal static bool PartyIsAtArena(string scene, ArenaReadiness readiness)
        {
            var mp = Main.Multiplayer;
            var local = Core.Logic?.Penitent;
            if (!mp.CurrentlyInLevel || local == null || local.Dead || Core.LevelManager.InsideChangeLevel)
                return readiness.Wait(scene, mp.PlayerName, "local-loading-or-dead");

            bool hasParty = false;
            bool localInside = readiness.WholeRoom || IsAtArenaEntrance(readiness, local.transform.position,
                local.DamageArea?.DamageAreaCollider?.bounds ?? default);
            foreach (var status in mp.OtherPlayerManager.AllConnectedPlayers)
            {
                if (status == null || status.Team != mp.PlayerTeam || status.Name == mp.PlayerName)
                    continue;
                hasParty = true;
                if (!localInside) return readiness.Wait(scene, mp.PlayerName, "outside-trigger");
                if (status.CurrentScene != scene) return readiness.Wait(scene, status.Name, "other-room");
                if (status.IsWatchingOtherRoom) return readiness.Wait(scene, status.Name, "spectating");
                var avatar = mp.OtherPlayerManager.FindActivePlayer(status.Name, logMissing: false);
                if (avatar == null) return readiness.Wait(scene, status.Name, "avatar-missing");
                if (avatar.IsDead) return readiness.Wait(scene, status.Name, "dead");
                if (!readiness.WholeRoom && !IsAtArenaEntrance(readiness, avatar.transform.position, avatar.ArenaBody))
                    return readiness.Wait(scene, status.Name, "outside-trigger");
            }
            if (!hasParty) return true;
            if (readiness.ReadySince < 0f)
            {
                readiness.ReadySince = Time.unscaledTime;
                readiness.LastReason = null;
            }
            return Time.unscaledTime - readiness.ReadySince >= ArenaGatherSeconds;
        }

        internal static bool IsAtArenaEntrance(ArenaReadiness readiness, Vector2 position, Bounds body)
        {
            if (readiness.WholeRoom) return true;
            const float tolerance = 0.12f;
            if (body.size.x < 0.01f || body.size.y < 0.01f)
                body = new Bounds(position + Vector2.up * 0.55f, new Vector2(0.6f, 1.1f));
            body.Encapsulate((Vector3)position);
            body.Expand(tolerance * 2f);
            Vector2 min = body.min, max = body.max;
            var trigger = readiness.RequiredTrigger;
            Rect? required = readiness.GatherArea;
            if (!required.HasValue && (trigger == null || !trigger.enabled || !trigger.gameObject.activeInHierarchy))
                required = readiness.EntranceBox;
            if (required is Rect area)
                return max.x >= area.xMin && min.x <= area.xMax && max.y >= area.yMin && min.y <= area.yMax;
            if (trigger != null)
            {
                // Do not replace a mandatory gate by a broad radius. For non-axis-aligned
                // geometry also test the native shape, not just its bounding rectangle.
                if (!trigger.enabled || !trigger.gameObject.activeInHierarchy) return false;
                var bounds = trigger.bounds;
                if (max.x < bounds.min.x || min.x > bounds.max.x || max.y < bounds.min.y || min.y > bounds.max.y)
                    return false;
                if (trigger is BoxCollider2D && Mathf.Abs(trigger.transform.up.y) > 0.9999f)
                    return true;
                Vector2 point = new Vector2(Mathf.Clamp(bounds.center.x, min.x, max.x),
                    Mathf.Clamp(bounds.center.y, min.y, max.y));
                return trigger.OverlapPoint(position) || trigger.OverlapPoint(position + Vector2.up * 0.55f) ||
                    trigger.OverlapPoint(point) || trigger.OverlapPoint(min) || trigger.OverlapPoint(max) ||
                    trigger.OverlapPoint(new Vector2(min.x, max.y)) || trigger.OverlapPoint(new Vector2(max.x, min.y));
            }
            Vector2 nearest = new Vector2(Mathf.Clamp(readiness.Entrance.x, min.x, max.x),
                Mathf.Clamp(readiness.Entrance.y, min.y, max.y));
            if ((nearest - readiness.Entrance).sqrMagnitude > ArenaGatherRadius * ArenaGatherRadius)
                return false;
            if (readiness.NativeArea == null || !readiness.NativeArea.enabled) return true;
            Bounds native = readiness.NativeArea.bounds;
            native.Expand(1.5f);
            return max.x >= native.min.x && min.x <= native.max.x && max.y >= native.min.y && min.y <= native.max.y;
        }

        internal sealed class ArenaReadiness
        {
            internal Vector2 Entrance;
            internal Collider2D NativeArea;
            private Collider2D _trigger;
            internal Collider2D RequiredTrigger
            {
                get => _trigger;
                set
                {
                    _trigger = value;
                    EntranceBox = CaptureEntranceBox(value);
                }
            }
            internal Rect? EntranceBox { get; private set; }
            internal Rect? GatherArea;
            internal bool WholeRoom;
            internal float ReadySince = -1f;
            internal string LastReason;
            private float _nextLog;

            internal bool Wait(string scene, string player, string reason)
            {
                ReadySince = -1f;
                string detail = player + "/" + reason;
                if (detail != LastReason && Time.realtimeSinceStartup >= _nextLog)
                {
                    LastReason = detail;
                    _nextLog = Time.realtimeSinceStartup + 1f;
                    ModLog.Info($"[CoopReady] room={scene} player={player} reason={reason}");
                }
                return false;
            }
        }

        internal BossFightManager FindOnlyEncounter(GameObject owner)
        {
            string room = GetCurrentScene();
            if (!BreakableSyncManager.IsRoomLayer(room, owner.scene.name))
                return null;
            BossFightManager result = null;
            foreach (var fight in BossSceneIndex.Fights(GetCurrentScene()))
            {
                if (fight == null || !fight.gameObject.activeInHierarchy) continue;
                if (!IsFightInRoom(fight, room) || fight.Boss == null)
                    continue;
                if (result != null)
                    return null;
                result = fight;
            }
            return result;
        }

        internal BossFightManager FindChoreographyEncounter(Enemy actor)
        {
            if (!BossChoreographySync.Covers(actor))
                return null;
            var fight = FindFight(GetCurrentScene(), GetBossId(actor));
            return fight?.Boss == actor ? fight : null;
        }

        internal BossFightManager FindPartnerEncounter(Enemy actor)
        {
            foreach (var fight in BossSceneIndex.Fights(GetCurrentScene()))
                if (fight != null && fight.gameObject.activeInHierarchy && IsFightInRoom(fight, GetCurrentScene()) && BossChoreographySync.GetPartner(fight.Boss) == actor)
                    return fight;
            return null;
        }

        internal BossFightManager FindChoreographyIntro(Component starter) =>
            FindChoreographyEncounter(ResolveBossForIntro(starter) as Enemy);

        internal void RememberNativeArena(BossFightManager fight, string token)
        {
            string scene = GetCurrentScene();
            if (IsFightInRoom(fight, scene) && fight.Boss != null)
                _nativeArenaStarts[MakeKey(scene, GetBossId(fight.Boss))] = token;
        }

        internal bool HasGuestNativePresentation(BossFightManager fight) =>
            fight?.Boss != null &&
            _guestNativePresentations.Contains(MakeKey(GetCurrentScene(), GetBossId(fight.Boss)));

        internal bool HasHostCombatAuthorization(BossFightManager fight) =>
            fight?.Boss != null && _hostAuthorizedGuestFights.Contains(MakeKey(GetCurrentScene(), GetBossId(fight.Boss)));

        internal bool HasGuestChoreographyStart(BossFightManager fight) =>
            HasGuestNativePresentation(fight) || (BossChoreographySync.Covers(fight?.Boss) &&
                HasPlayedGuestIntro(GetCurrentScene(), GetBossId(fight.Boss)));

        internal void AnnounceNativePresentation(BossFightManager fight, string token)
        {
            string scene = GetCurrentScene();
            string bossId = GetBossId(fight.Boss);
            string key = MakeKey(scene, bossId);
            if (_nativePresentationTokens.ContainsKey(key) || FightIsDefeated(fight, scene, bossId))
                return;

            _nativePresentationTokens.Add(key, token);
            Main.Multiplayer.NetworkManager.SendBossIntroStart(scene, bossId, token);
            ModLog.Info($"[CoopBoss] Sent native presentation for {bossId} in {scene}");
        }

        private void SendNativeArena(string scene, string bossId)
        {
            if (_nativeArenaStarts.TryGetValue(MakeKey(scene, bossId), out string token))
                Main.Multiplayer.NetworkManager.SendBossIntroStart(scene, bossId, token);
        }

        private void ProcessPendingHostIntros(string scene)
        {
            if (_pendingHostIntros.Count == 0)
                return;

            List<string> readyKeys = new();
            foreach (KeyValuePair<string, PendingHostIntro> entry in _pendingHostIntros)
            {
                if (entry.Value.Component == null || entry.Value.Scene != scene)
                {
                    readyKeys.Add(entry.Key);
                    continue;
                }
                // A temporarily missing fight manager cannot authorize a pending intro.
                var fight = FindFight(scene, entry.Value.BossId);
                if (fight?.Boss != null && CanStartArena(fight))
                    readyKeys.Add(entry.Key);
            }

            foreach (string bossKey in readyKeys)
            {
                if (!_pendingHostIntros.TryGetValue(bossKey, out PendingHostIntro pending))
                    continue;
                _pendingHostIntros.Remove(bossKey);
                if (pending.Component == null || pending.Scene != scene) continue;
                var currentFight = FindFight(scene, pending.BossId);
                if (currentFight?.Boss == null || currentFight.Boss.Dead)
                    continue;

                string introKey = bossKey + "|" + pending.TriggerId;
                if (!_announcedIntros.Add(introKey))
                    continue;

                _hostIntroTriggers[bossKey] = pending.TriggerId;
                Main.Multiplayer.NotificationManager.HideBossWaitNotification();
                // Re-send after the guest has entered the scene; the server only
                // relays encounter signals to teammates in the same scene.
                Main.Multiplayer.NetworkManager.SendBossBlockStart(pending.Scene, pending.BossId);
                _announcedBossBlockSignals.Add(bossKey);
                Main.Multiplayer.NetworkManager.SendBossIntroStart(pending.Scene, pending.BossId, pending.TriggerId);
                ModLog.Info($"Released held host intro for boss {pending.BossId}; party is in {scene}");

                try
                {
                    _playingRemoteIntro = true;
                    if (BossChoreographySync.Covers(currentFight.Boss))
                        BossNativePresentation.ReleaseArena(currentFight);
                    pending.Method.Invoke(pending.Component, null);
                    _heldHostIntroReleasedAt[bossKey] = Time.unscaledTime;
                }
                catch (Exception exception)
                {
                    _announcedIntros.Remove(introKey);
                    ModLog.Error($"Failed to release held intro for boss {pending.BossId}: {exception.Message}");
                }
                finally
                {
                    _playingRemoteIntro = false;
                }
            }
        }

        internal bool CanReleaseHeldCombat(BossFightManager fight)
        {
            if (fight?.Boss == null)
                return true;
            if (!Main.Multiplayer.SteamSessionManager.IsHost)
                return !IsChoreographyPresenting(fight);

            string key = MakeKey(GetCurrentScene(), GetBossId(fight.Boss));
            return !_pendingHostIntros.ContainsKey(key) &&
                (!_heldHostIntroReleasedAt.TryGetValue(key, out float releasedAt) ||
                 Time.unscaledTime - releasedAt >= CombatRecoveryDelay);
        }

        private void ProcessHeldNativeStarts(string scene)
        {
            if (_heldNativeStarts.Count == 0 || Core.LevelManager.InsideChangeLevel ||
                Main.Multiplayer.NetworkManager.IsArriving || Main.Multiplayer.SpectatorCameraManager.IsViewingOtherRoom ||
                Core.Logic?.Penitent == null || Core.Logic.Penitent.Dead)
                return;

            bool host = Main.Multiplayer.SteamSessionManager.IsHost;
            foreach (string key in new List<string>(_heldNativeStarts.Keys))
            {
                if (!_heldNativeStarts.TryGetValue(key, out var pending))
                    continue;
                var fight = pending.Fight;
                if (!IsFightInRoom(fight, scene) || fight.Boss == null || fight.Boss.Dead || fight.IsFightStarted ||
                    key != MakeKey(scene, GetBossId(fight.Boss)))
                {
                    _heldNativeStarts.Remove(key);
                    continue;
                }

                // On a guest, reaching the local milestone must precede waiting for
                // host authorization. Otherwise the two sides can wait on each other.
                if (host)
                {
                    if (!CanStartArena(fight) || !CanReleaseHeldCombat(fight) ||
                        !NativeBossArenaSync.CanReleaseIntroCombat(fight)) continue;
                }
                else if (!NativeBossArenaSync.CanReleaseIntroCombat(fight) ||
                    !HasHostCombatAuthorization(fight) || !CanReleaseHeldCombat(fight))
                    continue;
                _heldNativeStarts.Remove(key);
                bool showLifeBar = pending.ShowLifeBar;
                try
                {
                    _applyingRemoteFightStart = true;
                    fight.StartBossFight(showLifeBar);
                    ModLog.Info($"Released held native fight start {GetBossId(fight.Boss)} after party and intro sync");
                }
                catch (Exception exception)
                {
                    ModLog.Error($"Failed to release held native fight: {exception.Message}");
                }
                finally
                {
                    _applyingRemoteFightStart = false;
                }
            }
        }

        public void ReceiveBossIntroStart(string playerName, string scene, string bossId, string triggerId)
        {
            if (Main.Multiplayer.SteamSessionManager.IsHost || playerName == Main.Multiplayer.PlayerName ||
                scene != GetCurrentScene() || string.IsNullOrEmpty(triggerId))
                return;

            string bossKey = MakeKey(scene, bossId);
            if (triggerId.StartsWith(NativeBossArenaSync.PresentationTokenPrefix, StringComparison.Ordinal))
            {
                if (!_guestNativePresentations.Contains(bossKey))
                    _pendingNativePresentations[bossKey] = triggerId;
                ReplayNativePresentation(scene, bossId, bossKey, triggerId);
                return;
            }
            if (triggerId.StartsWith(NativeBossArenaSync.TokenPrefix, StringComparison.Ordinal))
            {
                _nativeArenaStarts[bossKey] = triggerId;
                return;
            }
            string introKey = bossKey + "|" + triggerId;
            if (_guestNativePresentations.Contains(bossKey) || _playedGuestIntros.Contains(introKey))
                return;

            if (!_receivedBossBlockSignals.Contains(bossKey))
            {
                _pendingBossIntros[bossKey] = new PendingBossIntro(playerName, triggerId);
                ModLog.Info($"Received intro for boss {bossId}; waiting for the host BossBlock signal");
                return;
            }

            _pendingBossIntros[bossKey] = new PendingBossIntro(playerName, triggerId);
            if (!_pendingNativePresentations.ContainsKey(bossKey))
                PlaySynchronizedBossIntro(playerName, scene, bossId, triggerId);
        }

        private void RetryBossPresentations(string scene)
        {
            if ((_pendingNativePresentations.Count == 0 && _pendingBossIntros.Count == 0) ||
                Time.unscaledTime < _nextPresentationRetry)
                return;
            _nextPresentationRetry = Time.unscaledTime + 0.25f;
            foreach (string key in new List<string>(_pendingNativePresentations.Keys))
                ReplayNativePresentation(scene, key.Substring(scene.Length + 1), key, _pendingNativePresentations[key]);
            foreach (string key in new List<string>(_pendingBossIntros.Keys))
                if (_receivedBossBlockSignals.Contains(key) && !_pendingNativePresentations.ContainsKey(key) &&
                    _pendingBossIntros.TryGetValue(key, out var intro))
                    PlaySynchronizedBossIntro(intro.PlayerName, scene, key.Substring(scene.Length + 1), intro.TriggerId);
        }

        private void ReplayNativePresentation(string scene, string bossId, string key, string token)
        {
            BossFightManager fight = FindFight(scene, bossId);
            if (fight?.Boss == null)
                return;
            if (fight.IsFightStarted || FightIsDefeated(fight, scene, bossId) ||
                HasPlayedGuestIntro(scene, bossId) || !_guestNativePresentations.Add(key))
            {
                _pendingNativePresentations.Remove(key);
                return;
            }

            bool replayed = false;
            try
            {
                if (BossChoreographySync.Covers(fight.Boss))
                    BossNativePresentation.ReleaseArena(fight);
                replayed = NativeBossArenaSync.TryReplay(fight, scene, token, presentation: true);
            }
            catch (Exception exception)
            {
                ModLog.Warn($"[CoopBoss] Failed to replay native presentation for {bossId} in {scene}: {exception.Message}");
            }
            finally
            {
                if (!replayed)
                    _guestNativePresentations.Remove(key);
            }

            if (replayed)
            {
                if (TenPiedadSync.IsEncounter(fight))
                    ModLog.Info("[CoopDiag][TenPiedad] Replayed native camera and presentation state");
                _pendingNativePresentations.Remove(key);
                _pendingBossIntros.Remove(key);
                Main.Multiplayer.NotificationManager.HideBossWaitNotification();
                ModLog.Info($"[CoopBoss] Replayed native presentation for {bossId} in {scene}");
            }
        }

        public void ReceiveBossBlockStart(string playerName, string scene, string bossId)
        {
            if (Main.Multiplayer.SteamSessionManager.IsHost || playerName == Main.Multiplayer.PlayerName ||
                scene != GetCurrentScene() || string.IsNullOrEmpty(bossId))
                return;

            string key = MakeKey(scene, bossId);
            if (!_receivedBossBlockSignals.Add(key))
                return;

            ModLog.Info($"Received host BossBlock signal for boss {bossId}");
            if (_pendingBossIntros.TryGetValue(key, out PendingBossIntro pending))
            {
                if (!_pendingNativePresentations.ContainsKey(key))
                    PlaySynchronizedBossIntro(pending.PlayerName, scene, bossId, pending.TriggerId);
            }
        }

        private void PlaySynchronizedBossIntro(string playerName, string scene, string bossId, string triggerId)
        {
            string bossKey = MakeKey(scene, bossId);
            string key = bossKey + "|" + triggerId;
            if (!_playedGuestIntros.Add(key))
            {
                _pendingBossIntros.Remove(bossKey);
                return;
            }

            BossFightManager fight = FindFight(scene, bossId);
            if (fight?.Boss == null)
            {
                _playedGuestIntros.Remove(key);
                ModLog.Warn($"Host started boss intro {bossId}, but the local boss fight manager was not found in {scene}");
                return;
            }

            Component introComponent = null;
            MethodInfo introMethod = null;
            if (triggerId == "ElderBrotherIntroDummy|TriggerIntro")
            {
                foreach (global::ElderBrotherIntroDummy candidate in Resources.FindObjectsOfTypeAll<global::ElderBrotherIntroDummy>())
                {
                    if (candidate != null && candidate.gameObject.scene.isLoaded &&
                        BreakableSyncManager.IsRoomLayer(scene, candidate.gameObject.scene.name) &&
                        candidate.elderBro != null && candidate.elderBro.ElderBrother == fight.Boss &&
                        candidate.transform.parent?.gameObject.activeInHierarchy != false)
                    {
                        candidate.gameObject.SetActive(true);
                        introComponent = candidate;
                        introMethod = AccessTools.Method(typeof(global::ElderBrotherIntroDummy), "TriggerIntro");
                        break;
                    }
                }
                if (introComponent == null && fight.Boss is Gameplay.GameControllers.Bosses.ElderBrother.ElderBrother warden &&
                    warden.Behaviour != null && warden.Behaviour.gameObject.activeInHierarchy)
                {
                    introComponent = warden.Behaviour;
                    introMethod = AccessTools.Method(warden.Behaviour.GetType(), "IntroJump");
                }
            }
            else
            {
                int separator = triggerId.LastIndexOf('|');
                if (separator > 0 && separator < triggerId.Length - 1)
                {
                    string typeName = triggerId.Substring(0, separator);
                    string methodName = triggerId.Substring(separator + 1);
                    Type type = typeof(BossFightManager).Assembly.GetType(typeName);
                    if (BossIntroSyncPatch.IsNativeStarter(type, methodName))
                    {
                        introMethod = AccessTools.Method(type, methodName, Type.EmptyTypes);
                        foreach (Component candidate in fight.Boss.GetComponentsInChildren(type, true))
                            if (candidate != null && candidate.GetType() == type)
                            {
                                introComponent = candidate;
                                break;
                            }

                        if (introComponent == null)
                            foreach (var item in Resources.FindObjectsOfTypeAll(type))
                            {
                                if (item is not Component candidate || !candidate.gameObject.scene.isLoaded ||
                                    !BreakableSyncManager.IsRoomLayer(scene, candidate.gameObject.scene.name) ||
                                    ResolveBossForIntro(candidate) != fight.Boss)
                                    continue;
                                if (introComponent != null)
                                {
                                    introComponent = null;
                                    break;
                                }
                                introComponent = candidate;
                            }
                    }
                }
            }

            if (introComponent == null || introMethod == null ||
                (BossChoreographySync.Covers(fight.Boss) && !introComponent.gameObject.activeInHierarchy))
            {
                _playedGuestIntros.Remove(key);
                return;
            }

            try
            {
                _playingRemoteIntro = true;
                if (BossChoreographySync.Covers(fight.Boss))
                    BossNativePresentation.ReleaseArena(fight);
                introMethod.Invoke(introComponent, null);
                _pendingBossIntros.Remove(MakeKey(scene, bossId));
                Main.Multiplayer.NotificationManager.HideBossWaitNotification();
                ModLog.Info($"Played host-synchronized intro for {bossId} via {triggerId}");
                if (_pendingGuestFightStarts.Contains(MakeKey(scene, bossId)))
                    StartLocalBossFightFromHost(fight, playerName, scene, bossId);
            }
            catch (Exception exception)
            {
                _playedGuestIntros.Remove(key);
                ModLog.Error($"Failed to play host-synchronized intro {bossId} via {triggerId}: {exception.Message}");
            }
            finally
            {
                _playingRemoteIntro = false;
            }
        }

        private bool HoldNativeStart(BossFightManager fight, bool showLifeBar)
        {
            if (fight?.Boss == null || fight.IsFightStarted)
                return false;
            // Spawner-owned starts (Amanecidas) already have their own native retry.
            if (!Main.Multiplayer.SteamSessionManager.IsHost &&
                (!(EsdrasSync.IsEncounter(fight) || IsidoraSync.IsEncounter(fight) || PontiffSync.IsEncounter(fight)) ||
                 !HasGuestChoreographyStart(fight)))
                return false;
            string key = MakeKey(GetCurrentScene(), GetBossId(fight.Boss));
            _heldNativeStarts[key] = new HeldNativeStart { Fight = fight, ShowLifeBar = showLifeBar };
            return false;
        }

        public bool InterceptGuestFightStart(BossFightManager fight, bool showLifeBar)
        {
            if (CrisantaSync.IsEncounter(fight))
                return CrisantaSync.InterceptFightStart(fight, showLifeBar);
            if (PontiffSync.IsEncounter(fight) && (!PontiffSync.CanReleaseCombat(fight) ||
                (!Main.Multiplayer.SteamSessionManager.IsHost && !HasHostCombatAuthorization(fight))))
                return HoldNativeStart(fight, showLifeBar);
            if (!AmanecidaSync.CanReleaseCombat(fight))
                return HoldNativeStart(fight, showLifeBar);
            if (TenPiedadSync.IsEncounter(fight) && fight.IsFightStarted)
                return false;
            if (!Main.Multiplayer.NetworkManager.IsConnected || _applyingRemoteFightStart ||
                _playingRemoteIntro || fight == null)
                return true;

            if (!Main.Multiplayer.SteamSessionManager.IsHost && !HasGuestNativePresentation(fight) &&
                WaitForNativeArenaStart(fight))
                return false;

            if (Main.Multiplayer.SteamSessionManager.IsHost)
            {
                if ((TenPiedadSync.IsEncounter(fight) || ThreeAnguishesSync.IsEncounter(fight) ||
                    MelquiadesSync.IsEncounter(fight) || EsdrasSync.IsEncounter(fight) ||
                    IsidoraSync.IsEncounter(fight)) && !_committedNativeArenas.Contains(fight))
                    return false;
                if (!EsdrasSync.CanReleaseCombat(fight) || !IsidoraSync.CanReleaseCombat(fight))
                    return HoldNativeStart(fight, showLifeBar);

                string hostScene = GetCurrentScene();
                string hostBossId = fight.Boss != null ? GetBossId(fight.Boss) : string.Empty;
                if (!string.IsNullOrEmpty(hostScene) && !string.IsNullOrEmpty(hostBossId) &&
                    !CanStartArena(fight))
                {
                    ModLog.Info($"Held host fight start {hostBossId} until the party enters {hostScene}");
                    return HoldNativeStart(fight, showLifeBar);
                }
                return true;
            }

            Enemy boss = fight.Boss;
            string scene = GetCurrentScene();
            string bossId = boss != null ? GetBossId(boss) : string.Empty;
            if (string.IsNullOrEmpty(scene) || string.IsNullOrEmpty(bossId))
            {
                ModLog.Warn("Blocked a guest boss fight, but could not identify the scene or boss to request it from the host");
                return false;
            }

            string key = MakeKey(scene, bossId);
            if ((EsdrasSync.IsEncounter(fight) || IsidoraSync.IsEncounter(fight)) &&
                (!EsdrasSync.CanReleaseCombat(fight) || !IsidoraSync.CanReleaseCombat(fight) ||
                 !_hostAuthorizedGuestFights.Contains(key)))
                return HoldNativeStart(fight, showLifeBar);
            if (_hostAuthorizedGuestFights.Contains(key) ||
                (boss is ElderBrother && HasPlayedGuestIntro(scene, bossId)) ||
                (BossChoreographySync.Covers(boss) && (HasGuestNativePresentation(fight) || HasPlayedGuestIntro(scene, bossId))))
            {
                if (BossChoreographySync.Covers(boss))
                    BossNativePresentation.ReleaseArena(fight);
                return true;
            }

            RequestHostStart(key, scene, bossId);

            return false;
        }

        /// <summary>Guests request host authority and suppress a duplicate local intro.</summary>
        public void InterceptGuestAwareness(BossPlayerAwareness awareness, BossAwarenessArea area)
        {
            if (awareness == null || area == null || !area.containsPlayer ||
                !Main.Multiplayer.NetworkManager.IsConnected || Main.Multiplayer.SteamSessionManager.IsHost)
                return;

            BossFightManager fight = FindNearestFight(awareness.transform.position);
            if (fight != null && fight.Boss != null)
            {
                string scene = GetCurrentScene();
                string bossId = GetBossId(fight.Boss);
                string key = MakeKey(scene, bossId);
                if (!string.IsNullOrEmpty(scene) && !string.IsNullOrEmpty(bossId))
                {
                    if (!_hostAuthorizedGuestFights.Contains(key))
                        RequestHostStart(key, scene, bossId);
                }
            }

            if (fight == null || fight.Boss == null ||
                !_hostAuthorizedGuestFights.Contains(MakeKey(GetCurrentScene(), GetBossId(fight.Boss))))
                area.containsPlayer = false;
        }

        public void ReceiveBossFightRequest(string playerName, string scene, string bossId)
        {
            if (!Main.Multiplayer.SteamSessionManager.IsHost || playerName == Main.Multiplayer.PlayerName)
                return;

            BossFightManager fight = FindFight(scene, bossId);
            if (scene != GetCurrentScene())
            {
                ModLog.Info($"Guest {playerName} is waiting for the host to enter boss room {scene}");
                return;
            }

            if (fight == null || fight.Boss == null)
            {
                Main.Multiplayer.NetworkManager.SendBossFightDenied(scene, bossId);
                ModLog.Warn($"Rejected boss fight request {bossId}: host is not in the matching boss room or manager is unavailable");
                return;
            }

            string key = MakeKey(scene, bossId);
            bool hasIntro = _hostIntroTriggers.TryGetValue(key, out string triggerId) &&
                HasAnnouncedBossIntro(scene, bossId);
            if ((!fight.IsFightStarted || NativeBossArenaSync.UsesNativePresentation(fight) ||
                BossChoreographySync.Covers(fight.Boss)) &&
                _nativePresentationTokens.TryGetValue(key, out string presentation))
                Main.Multiplayer.NetworkManager.SendBossIntroStart(scene, bossId, presentation);
            if (hasIntro || fight.IsFightStarted)
            {
                Main.Multiplayer.NetworkManager.SendBossBlockStart(scene, bossId);
                if (hasIntro)
                    Main.Multiplayer.NetworkManager.SendBossIntroStart(scene, bossId, triggerId);
                if (fight.IsFightStarted)
                {
                    SendNativeArena(scene, bossId);
                    Main.Multiplayer.NetworkManager.SendBossFightStart(scene, bossId);
                }
                ModLog.Info($"Re-sent boss {bossId} presentation/active combat to guest {playerName}");
                return;
            }

            // A guest request is only a notice. The host's own proximity trigger
            // starts the presentation and the normal update loop broadcasts it.
            ModLog.Info($"Guest {playerName} is waiting for the host to approach boss {bossId}");
        }

        public void ReceiveBossFightDenied(string playerName, string scene, string bossId)
        {
            if (playerName == Main.Multiplayer.PlayerName)
                return;

            string key = MakeKey(scene, bossId);
            if (_pendingBossRequests.Remove(key))
            {
                ModLog.Warn($"Host could not start requested boss fight {bossId} in {scene}");
            }
        }

        public void ReceiveBossState(string playerName, string scene, string bossId, Vector3 position,
            Quaternion rotation, byte visual, int animationHash, float animationTime, float life, string targetName,
            float stamp, float rate)
        {
            if (Main.Multiplayer.SteamSessionManager.IsHost || playerName == Main.Multiplayer.PlayerName ||
                scene != GetCurrentScene() || string.IsNullOrEmpty(bossId))
                return;

            if (bossId.EndsWith(AmanecidaSync.ArenaStateSuffix, StringComparison.Ordinal))
            {
                AmanecidaSync.ReceiveArenaState(bossId.Substring(0, bossId.Length - AmanecidaSync.ArenaStateSuffix.Length),
                    position, visual, life);
                return;
            }

            string key = MakeKey(scene, bossId);
            if (_hostAuthorizedGuestFights.Add(key))
                Main.Multiplayer.NotificationManager.HideBossWaitNotification();
            BossPlayback.Push(playerName, key, new BossState(
                position, rotation, visual, animationHash, animationTime, life, Time.unscaledTime, targetName, stamp, rate));
        }

        internal bool RelayGuestBossAttack(Enemy boss, Hit hit, EnemyDamageArea area = null)
        {
            if (CrisantaSync.IsDamageLocked(boss))
                return true;
            if (!Main.Multiplayer.NetworkManager.IsConnected || Main.Multiplayer.SteamSessionManager.IsHost ||
                _applyingRemoteDamage || boss == null || hit.AttackingEntity == null)
                return false;
            string scene = GetCurrentScene(), id = GetBossId(boss);
            var fight = FindDamageEncounter(scene, ref id, boss);
            if (fight == null || !fight.IsFightStarted)
                return false;
            if (IsChoreographyPresenting(fight))
                return true;

            var player = Core.Logic?.Penitent;
            if (player != null && hit.DamageAmount > 0f && !float.IsInfinity(hit.DamageAmount) &&
                (hit.AttackingEntity.GetComponentInParent<Gameplay.GameControllers.Penitent.Penitent>() == player ||
                 PenitentSkillVisualSync.IsLocalAttackEffect(hit.AttackingEntity)))
                Main.Multiplayer.NetworkManager.SendBossPlayerDamage("*", scene,
                    BossHitRequestPrefix + SierpesSync.GuestHitId(id, boss, area), hit, SwordImpactSync.IsSwordAttack);
            return true;
        }

        internal bool IgnoreGuestBossLifeChange(Entity entity)
        {
            if (_applyingRemoteDamage || !Main.Multiplayer.NetworkManager.IsConnected ||
                Main.Multiplayer.SteamSessionManager.IsHost || entity == null)
                return false;
            string id = GetBossId(entity);
            var fight = FindDamageEncounter(GetCurrentScene(), ref id, entity);
            return fight != null && fight.IsFightStarted;
        }

        public void SendBossDamage(Entity entity, float amount, string hitSound)
        {
            if (!Main.Multiplayer.SteamSessionManager.IsHost || entity == null || amount <= 0)
                return;

            string scene = GetCurrentScene();
            string bossId = GetBossId(entity);
            if (string.IsNullOrEmpty(scene) || FindDamageEncounter(scene, ref bossId, entity) == null ||
                string.IsNullOrEmpty(bossId))
                return;

            bool defeat = entity.Dead || entity.CurrentLife <= 0f;
            if (defeat && entity is Gameplay.GameControllers.Bosses.Crisanta.Crisanta)
                CrisantaEndingSync.SendRoute(scene, bossId);
            Main.Multiplayer.NetworkManager.SendBossDamage(scene, bossId, amount, defeat, hitSound);
        }

        public void SendBossPlayerDamage(string targetName, Entity boss, Hit hit)
        {
            if (!Main.Multiplayer.SteamSessionManager.IsHost || hit.DamageAmount <= 0)
                return;

            if (!IsCurrentBoss(boss))
            {
                ModLog.Warn($"Remote player damage callback came from a non-current boss entity: {boss?.name ?? "null"}");
                return;
            }

            string scene = GetCurrentScene();
            string bossId = GetBossId(boss);
            if (string.IsNullOrEmpty(scene) || string.IsNullOrEmpty(bossId))
                return;

            Main.Multiplayer.NetworkManager.SendBossPlayerDamage(targetName, scene, bossId, hit);
            ModLog.Info($"Relaying boss {bossId} hit to remote player {targetName}: {hit.DamageAmount} damage, type {hit.DamageType}/{hit.DamageElement}");
        }

        public void ReceiveBossPlayerDamage(string senderName, string targetName, string scene, string bossId,
            float amount, DamageArea.DamageType damageType, DamageArea.DamageElement damageElement,
            float force, byte flags, string soundId, bool swordImpact = false)
        {
            if (scene != GetCurrentScene() || !(amount > 0f) || float.IsInfinity(amount) ||
                float.IsInfinity(force) || float.IsNaN(force))
                return;
            if (bossId.StartsWith(BossHitRequestPrefix, StringComparison.Ordinal))
            {
                if (Main.Multiplayer.SteamSessionManager.IsHost && targetName == "*")
                    ApplyGuestBossAttack(senderName, scene, bossId.Substring(BossHitRequestPrefix.Length),
                        CreateHit(amount, damageType, damageElement, force, flags, soundId), swordImpact);
                return;
            }
            if (Main.Multiplayer.SteamSessionManager.IsHost || targetName != Main.Multiplayer.PlayerName)
                return;

            if (Core.Logic?.Penitent == null)
                return;

            string key = MakeKey(scene, bossId);
            BossFightManager fight = FindFight(scene, bossId);
            Enemy localBoss = fight != null ? fight.Boss : null;
            if (WaitForNativeArenaStart(fight) ||
                (TenPiedadSync.IsEncounter(fight) && !NativeBossArenaSync.TenPiedadCombatReady) ||
                (BossChoreographySync.Covers(localBoss) && (!fight.IsFightStarted || IsChoreographyPresenting(fight))))
                return;
            if (fight != null)
            {
                _hostAuthorizedGuestFights.Add(key);
                localBoss = fight.Boss;
                if (localBoss != null && !fight.IsFightStarted)
                {
                    try
                    {
                        _applyingRemoteFightStart = true;
                        fight.StartBossFight();
                    }
                    catch (Exception exception)
                    {
                        ModLog.Error($"Failed to start local boss fight {bossId} before applying a host hit: {exception.Message}");
                    }
                    finally
                    {
                        _applyingRemoteFightStart = false;
                    }
                }
            }

            if (localBoss == null || localBoss.Dead)
                return;

            Hit hit = CreateHit(amount, damageType, damageElement, force, flags, soundId);
            hit.AttackingEntity = localBoss.gameObject;

            try
            {
                float lifeBefore = Core.Logic.Penitent.CurrentLife;
                _applyingIncomingBossHit = true;
                Core.Logic.Penitent.Damage(hit);
                float lifeAfter = Core.Logic.Penitent.CurrentLife;
                ModLog.Info($"Applied boss {bossId} hit from host {senderName} to {targetName}: raw {amount} damage, " +
                    $"type {damageType}/{damageElement}, life {lifeBefore} -> {lifeAfter}");
            }
            catch (Exception exception)
            {
                ModLog.Error($"Failed to apply relayed boss hit: {exception.Message}");
            }
            finally
            {
                _applyingIncomingBossHit = false;
            }
        }

        private static Hit CreateHit(float amount, DamageArea.DamageType damageType, DamageArea.DamageElement damageElement,
            float force, byte flags, string soundId) => new Hit
        {
            DamageAmount = amount,
            DamageType = damageType,
            DamageElement = damageElement,
            Force = force,
            Unnavoidable = (flags & 1) != 0,
            Unparriable = (flags & 2) != 0,
            Unblockable = (flags & 4) != 0,
            ThrowbackDirByOwnerPosition = (flags & 8) != 0,
            DestroysProjectiles = (flags & 16) != 0,
            DontSpawnBlood = (flags & 32) != 0,
            forceGuardslide = (flags & 64) != 0,
            CheckOrientationsForGuardslide = (flags & 128) != 0,
            HitSoundId = soundId
        };

        private void ApplyGuestBossAttack(string playerName, string scene, string bossId, Hit hit, bool swordImpact)
        {
            var attacker = Main.Multiplayer.OtherPlayerManager.FindActivePlayer(playerName);
            if (MelquiadesSync.TryApplyHolderHit(bossId, attacker, hit))
                return;
            int tongue = SierpesSync.ReadGuestHitId(ref bossId);
            var fight = FindDamageEncounter(scene, bossId, out var boss);
            if (attacker == null || attacker.IsDead || boss == null || !fight.IsFightStarted ||
                (TenPiedadSync.IsEncounter(fight) && !NativeBossArenaSync.TenPiedadCombatReady) ||
                (EsdrasSync.IsEncounter(fight) && !boss.gameObject.activeInHierarchy) ||
                FightIsDefeated(fight, scene, GetBossId(fight.Boss)) || IsChoreographyPresenting(fight))
                return;
            string key = MakeKey(scene, bossId);
            _bossTargetCycles[key] = new BossTargetCycle(attacker.gameObject,
                Time.unscaledTime + BOSS_TARGET_AFTER_DAMAGE_DURATION);
            boss.Target = attacker.gameObject;
            hit.AttackingEntity = attacker.gameObject;

            Vector3? previousPoint = SwordImpactSync.AudioPoint;
            if (swordImpact)
                SwordImpactSync.AudioPoint = SwordImpactSync.ImpactPoint(boss);
            try
            {
                if (tongue >= 0 && boss is Gameplay.GameControllers.Bosses.Snake.Snake snake)
                    SierpesSync.ApplyGuestHit(snake, hit, tongue);
                else if (boss is IDamageable damageable)
                    damageable.Damage(hit);
                else if (boss.EntityDamageArea is EnemyDamageArea area)
                    area.TakeDamage(hit, false);
            }
            finally { SwordImpactSync.AudioPoint = previousPoint; }
        }

        public void ReceiveBossDamage(string playerName, string scene, string bossId, float amount, bool defeated, string hitSound)
        {
            if (Main.Multiplayer.SteamSessionManager.IsHost || playerName == Main.Multiplayer.PlayerName ||
                !(amount > 0f) || float.IsInfinity(amount))
                return;

            if (scene != GetCurrentScene())
                return;

            BossFightManager fight = FindDamageEncounter(scene, bossId, out var boss);
            if (boss == null || boss.Dead)
                return;
            bool choreographed = BossChoreographySync.Covers(fight.Boss);
            bool waitingForPartner = EsdrasSync.IsEncounter(fight) && boss is Perpetua && !boss.gameObject.activeInHierarchy;
            if (choreographed && (!fight.IsFightStarted || IsChoreographyPresenting(fight) || waitingForPartner))
            {
                if (!_pendingChoreographyDamage.TryGetValue(bossId, out var queue))
                    _pendingChoreographyDamage.Add(bossId, queue = new Queue<PendingDamage>());
                queue.Enqueue(new PendingDamage(playerName, amount, defeated, hitSound));
                return;
            }

            try
            {
                _applyingRemoteDamage = true;
                var warden = boss as ElderBrother;
                float lethalDamage = boss.CurrentLife + boss.Stats.Defense.Final;
                if (defeated)
                {
                    if (boss is Gameplay.GameControllers.Bosses.PontiffSword.PontiffSword)
                        BossPlayback.Remove(MakeKey(scene, bossId));
                    amount = Mathf.Max(amount, lethalDamage);
                    CrisantaSync.PrepareDeath(boss);
                    MelquiadesSync.PrepareDeath(boss);
                    if (TenPiedadSync.IsEncounter(fight))
                        TenPiedadSync.ClearRoom(resumeBehaviour: false);
                    if (Protocol.IsThreeAnguishesRoom(scene) &&
                        boss is TresAngustiasMaster anguishes)
                        anguishes.Invencible = false;
                }

                string finalSound = warden != null && amount >= lethalDamage
                    ? WardenFinalHitSound?.GetValue(warden) as string : null;
                float lifeBefore = boss.CurrentLife;
                if ((defeated || choreographed) && warden == null && boss is IDamageable native && Core.Logic?.Penitent != null)
                {
                    var hit = new Hit
                    {
                        AttackingEntity = Core.Logic.Penitent.gameObject,
                        DamageAmount = amount,
                        Unblockable = true,
                        Unparriable = true,
                        HitSoundId = hitSound
                    };
                    if (choreographed)
                        BossChoreographyDamagePatch.Replay(boss, native, hit);
                    else
                        native.Damage(hit);
                    if (defeated && (!choreographed || PontiffSync.IsBoss(boss)) && !boss.Dead && boss.CurrentLife > 0f)
                        boss.Damage(boss.CurrentLife + boss.Stats.Defense.Final, hitSound);
                }
                else
                    boss.Damage(amount, finalSound ?? hitSound);

                if (warden != null && (warden.Dead || warden.CurrentLife <= 0f))
                    CompleteRemoteWardenDeath(warden);
                else if (boss is not Gameplay.GameControllers.Bosses.Snake.Snake && boss.CurrentLife < lifeBefore)
                    boss.GetComponentInChildren<DamageEffect.DamageEffectScript>()?.Blink(0f, 0.15f);

                ModLog.Info($"Applied {amount} shared damage from {playerName} to boss {bossId}");
            }
            catch (Exception exception)
            {
                ModLog.Error($"Failed to apply shared boss damage: {exception.Message}");
            }
            finally
            {
                _applyingRemoteDamage = false;
            }
        }

        private static void CompleteRemoteWardenDeath(ElderBrother warden)
        {
            WardenJumpSync.Clear();
            var collider = warden.DamageArea?.DamageAreaCollider;
            if (collider != null)
                collider.enabled = false;

            warden.Target = null;
            warden.Behaviour?.Death();
            if (warden.slowTimeCurve != null)
                Core.Logic?.ScreenFreeze?.Freeze(0.01f, 2f, 0f, warden.slowTimeCurve);
        }

        private void SendState(string scene, string bossId, Enemy boss)
        {
            var sword = boss as Gameplay.GameControllers.Bosses.PontiffSword.PontiffSword;
            Animator animator = sword != null ? PontiffSync.SwordAnimator(sword) : boss.Animator;
            AnimatorStateInfo state = animator != null
                ? animator.GetCurrentAnimatorStateInfo(0)
                : default;
            byte visual = boss.gameObject.activeSelf ? (byte)2 : (byte)0;
            var renderer = sword != null ? PontiffSync.SwordSprite(sword) : boss.SpriteRenderer;
            if (renderer != null)
            {
                visual |= 8;
                if (renderer.flipX) visual |= 1;
                if (renderer.enabled && (boss is not Gameplay.GameControllers.Bosses.Crisanta.Crisanta ||
                    renderer.color.a > 0.01f)) visual |= 4;
            }
            if (sword != null && sword.DamageArea?.DamageAreaCollider is Collider2D swordCollider && swordCollider != null)
            {
                visual |= 16;
                if (swordCollider.enabled && swordCollider.gameObject.activeInHierarchy)
                    visual |= 32;
            }
            if (boss is Gameplay.GameControllers.Bosses.Crisanta.Crisanta && boss.IsGuarding)
                visual |= 16;
            if (boss is Isidora isidora)
                visual |= IsidoraSync.PackPhase(isidora);
            if (boss is Gameplay.GameControllers.Bosses.PietyMonster.PietyMonster piety)
                visual |= TenPiedadSync.PackBodyBarrier(piety);

            GameObject target = boss.Target;
            string targetName = target == null ? string.Empty
                : target == Core.Logic?.Penitent?.gameObject ? Main.Multiplayer.PlayerName
                : target.GetComponent<Players.OtherPlayerScript>()?.PlayerName;

            float rate = BossPlayback.Rate(animator, state);
            if (rate != 0f && UsesLiveClip(boss) &&
                !EnemySpritePlayback.TryBossSprite(animator, renderer, state.fullPathHash, state.normalizedTime, out _))
                rate = 0f;
            Main.Multiplayer.NetworkManager.SendBossState(
                scene, bossId, boss.transform.position, boss.transform.rotation,
                visual, state.fullPathHash, state.normalizedTime, EnemyScaling.Capture(boss), targetName, rate);
        }

        private static void SendPartState(string scene, string bossId, BossChoreographySync.BossPart part)
        {
            var renderer = part.Sprite;
            var gameObject = part.Transform.gameObject;
            bool active = part.MirrorLocalScale ? gameObject.activeSelf : gameObject.activeInHierarchy;
            byte visual = active ? (byte)2 : (byte)0;
            if (renderer != null)
            {
                visual |= 8;
                if (renderer.flipX) visual |= 1;
                if (renderer.enabled) visual |= 4;
            }
            if (part.Collider != null)
            {
                visual |= 16;
                if (part.Collider.enabled && part.Collider.gameObject.activeInHierarchy)
                    visual |= 32;
            }
            var animator = part.Animator;
            var animation = animator != null && animator.isActiveAndEnabled && animator.runtimeAnimatorController != null
                ? animator.GetCurrentAnimatorStateInfo(0) : default;
            string headSprite = null;
            if (bossId == MelquiadesSync.BossId && MelquiadesSync.IsRoom(scene) &&
                part.Suffix == MelquiadesSync.HeadPartSuffix && renderer != null)
            {
                visual |= MelquiadesSync.HeadSpriteFrame;
                headSprite = EnemyDeathVisuals.EncodeSprite(renderer.sprite);
            }
            Vector3 position = part.MirrorLocalScale ? part.Transform.localScale : part.Transform.position;
            Main.Multiplayer.NetworkManager.SendBossState(scene, bossId + part.Suffix, position,
                part.Transform.rotation, visual, animation.fullPathHash, animation.normalizedTime, 0f, headSprite, BossPlayback.Rate(animator, animation));
        }

        private void ApplyRemoteStates(string scene, BossFightManager[] fights)
        {
            foreach (BossFightManager fight in fights)
            {
                Enemy boss = fight != null ? fight.Boss : null;
                if (boss == null || !IsFightInRoom(fight, scene))
                    continue;

                string bossId = GetBossId(boss);
                string key = MakeKey(scene, bossId);
                if (FightIsDefeated(fight, scene, bossId))
                {
                    if (TenPiedadSync.IsEncounter(fight))
                        TenPiedadSync.ClearRoom(resumeBehaviour: false);
                    if (boss is ElderBrother) WardenJumpSync.Clear();
                    BossPlayback.Remove(key);
                    _pendingBossRequests.Remove(key);
                    _pendingGuestFightStarts.Remove(key);
                    continue;
                }

                if (_pendingBossRequests.ContainsKey(key) && !fight.IsFightStarted)
                    RequestHostStart(key, scene, bossId);

                if (!fight.IsFightStarted && _pendingGuestFightStarts.Contains(key) && BossChoreographySync.Covers(boss))
                    StartChoreographedCombat(fight, scene, bossId, key);
                if (fight.IsFightStarted)
                    _pendingGuestFightStarts.Remove(key);

                float snapDistance = boss is Gameplay.GameControllers.Bosses.Crisanta.Crisanta ? 3f : 5f;
                if (!BossPlayback.TryRead(key, out BossState state, snapDistance: snapDistance))
                    continue;

                // A host can pause its own game while opening the map or settings.
                // When snapshots stop arriving, stop forcing the old pose onto
                // the guest so their local boss simulation does not freeze.
                if (Time.unscaledTime - state.ReceivedAt > STATE_STALE_AFTER)
                    continue;

                if (!fight.IsFightStarted)
                {
                    // Elder Brother starts combat through its own scripted intro.
                    // Applying a snapshot early can skip that sequence.
                    if (boss is Gameplay.GameControllers.Bosses.ElderBrother.ElderBrother &&
                        !HasPlayedGuestIntro(scene, bossId) && Time.unscaledTime >= _nextIntroRecovery)
                    {
                        _nextIntroRecovery = Time.unscaledTime + 1f;
                        Main.Multiplayer.NetworkManager.SendBossFightRequest(scene, bossId);
                    }
                    if (boss is Gameplay.GameControllers.Bosses.ElderBrother.ElderBrother)
                    {

                        if (!HasPlayedGuestIntro(scene, bossId))
                            continue;
                        if (!_hostAuthorizedGuestFights.Contains(key))
                        {
                            if (Time.unscaledTime >= _nextIntroRecovery)
                            {
                                _nextIntroRecovery = Time.unscaledTime + 1f;
                                Main.Multiplayer.NetworkManager.SendBossFightRequest(scene, bossId);
                            }
                            continue;
                        }

                        // The native Start Combat state can release the guest before the fallback timer.
                        if (!_guestWardenIntroReleased)
                        {
                            if (!_guestCombatWaitSince.TryGetValue(key, out float since))
                            {
                                _guestCombatWaitSince[key] = Time.unscaledTime;
                                continue;
                            }
                            if (Time.unscaledTime - since < CombatRecoveryDelay)
                                continue;
                            _guestCombatWaitSince[key] = Time.unscaledTime;
                        }
                        ModLog.Info($"Recovering guest combat start for {bossId} after synchronized intro");
                    }

                    if (_pendingBossIntros.ContainsKey(key) ||
                        (_replayedArenaStarts.Contains(key) && _guestCombatWaitSince.TryGetValue(key, out float arenaSince) &&
                         Time.unscaledTime - arenaSince < CombatRecoveryDelay))
                        continue;

                    _hostAuthorizedGuestFights.Add(key);
                    StartLocalBossFightFromHost(fight, "host", scene, bossId);
                    if (!fight.IsFightStarted)
                        continue;
                }

                if (IsChoreographyPresenting(fight) ||
                    (TenPiedadSync.IsEncounter(fight) && !NativeBossArenaSync.TenPiedadCombatReady) ||
                    (boss is Gameplay.GameControllers.Bosses.BurntFace.BurntFace && BurntFaceSync.IntroRunning))
                    continue;
                if (boss is TresAngustiasMaster anguishes && ThreeAnguishesSync.IsPresenting(anguishes))
                    continue;

                // Apply after the local boss update so its independent AI cannot leave
                // the remote copy at a different position between network snapshots.
                if (state.TargetName != null)
                {
                    GameObject target = state.TargetName == Main.Multiplayer.PlayerName
                        ? Core.Logic?.Penitent?.gameObject
                        : string.IsNullOrEmpty(state.TargetName) ? null
                        : Main.Multiplayer.OtherPlayerManager.FindActivePlayer(state.TargetName)?.gameObject;
                    boss.Target = target;
                }

                if (boss is Gameplay.GameControllers.Bosses.PietyMonster.PietyMonster piety &&
                    TenPiedadSync.ApplyHostPose(piety, state.Position, state.Rotation, state.Visual,
                        state.AnimationHash, state.AnimationTime))
                {
                    if (state.Life > 0f && !boss.Dead)
                        EnemyScaling.SetLife(boss, state.Life);
                    continue;
                }

                if (boss is Gameplay.GameControllers.Bosses.Crisanta.Crisanta replica &&
                    CrisantaSync.ApplyHostPose(replica, state.Position, state.Rotation, state.Visual,
                        state.AnimationHash, state.AnimationTime))
                    continue;

                if (MelquiadesSync.IsEncounter(fight) &&
                    boss is Gameplay.GameControllers.Bosses.BejeweledSaint.BejeweledSaintHead melquiades)
                {
                    var parts = MelquiadesSync.GetParts(melquiades);
                    MelquiadesSync.BeginReplica(melquiades);
                    foreach (var part in parts)
                        if (part.Transform != null && BossPlayback.TryRead(MakeKey(scene, bossId + part.Suffix), out var pose,
                                part.MirrorLocalScale, snapDistance: 4f, spriteName: true) &&
                            Time.unscaledTime - pose.ReceivedAt <= STATE_STALE_AFTER)
                            MelquiadesSync.ApplyHostPart(part, pose);
                    continue;
                }

                if (BossChoreographySync.Covers(boss))
                {
                    ApplyChoreographedPose(boss, state);
                    if (boss is Isidora isidora)
                        IsidoraSync.ApplyPhase(isidora, state.Visual);
                    var partner = BossChoreographySync.GetPartner(boss);
                    if (partner != null && BossPlayback.TryRead(MakeKey(scene, GetPartnerId(bossId)), out var partnerPose) &&
                        Time.unscaledTime - partnerPose.ReceivedAt <= STATE_STALE_AFTER)
                    {
                        EsdrasSync.ApplyPartnerEntrance(fight, partner, partnerPose);
                        partner.Target = boss.Target;
                        if (partner is Gameplay.GameControllers.Bosses.PontiffSword.PontiffSword sword)
                            PontiffSync.ApplySwordPose(sword, partnerPose);
                        else
                            ApplyChoreographedPose(partner, partnerPose);
                        if (IsidoraSync.IsEncounter(fight))
                            IsidoraSync.ApplyBonfirePose(partner, partnerPose);
                    }
                    foreach (var part in BossChoreographySync.GetParts(boss))
                        if (BossPlayback.TryRead(MakeKey(scene, bossId + part.Suffix), out var partPose, part.MirrorLocalScale) &&
                            Time.unscaledTime - partPose.ReceivedAt <= STATE_STALE_AFTER)
                            ApplyPartPose(part, partPose);
                    continue;
                }

                bool nativeJump = boss is ElderBrother warden && WardenJumpSync.OwnsPose(warden, state.ReceivedAt);
                if (!nativeJump)
                {
                    boss.transform.position = state.Position;
                    boss.transform.rotation = state.Rotation;
                }
                bool bodyActive = (state.Visual & 2) != 0;
                if (boss.gameObject.activeSelf != bodyActive)
                    boss.gameObject.SetActive(bodyActive);
                if (boss.SpriteRenderer != null && (state.Visual & 8) != 0)
                {
                    boss.SpriteRenderer.flipX = (state.Visual & 1) != 0;
                    if (boss is not TresAngustiasMaster master || !ThreeAnguishesSync.HasReplicaVisibility(master))
                        boss.SpriteRenderer.enabled = (state.Visual & 4) != 0;
                }
                if (state.Life > 0f && !boss.Dead)
                    EnemyScaling.SetLife(boss, state.Life);

                Animator animator = boss.Animator;
                if (!nativeJump && animator != null && state.AnimationHash != 0)
                {
                    AnimatorStateInfo local = animator.GetCurrentAnimatorStateInfo(0);
                    if (local.fullPathHash != state.AnimationHash ||
                        Mathf.Abs(local.normalizedTime - state.AnimationTime) > ANIMATION_CORRECTION_THRESHOLD)
                        animator.Play(state.AnimationHash, 0, state.AnimationTime);
                }
                if (boss is Gameplay.GameControllers.Bosses.BlindBaby.WickerWurm wurm)
                {
                    ExpositoWurmSync.Update(wurm);
                    if (BossPlayback.TryRead(MakeKey(scene, bossId + ExpositoGrabSync.BabyPoseSuffix), out var babyPose, snapDistance: 4f) &&
                        Time.unscaledTime - babyPose.ReceivedAt <= STATE_STALE_AFTER)
                        ExpositoGrabSync.ApplyBabyPose(wurm, babyPose.Position, babyPose.Rotation);
                }
                if (boss is Gameplay.GameControllers.Bosses.BurntFace.BurntFace face)
                    BurntFaceSync.Update(face);
            }
        }

        private void ApplyPendingChoreographyDamage(string scene, string id)
        {
            if (!_pendingChoreographyDamage.TryGetValue(id, out var queue) ||
                FindDamageEncounter(scene, id, out var boss) == null || boss == null)
                return;
            _pendingChoreographyDamage.Remove(id);
            while (queue.Count > 0)
            {
                var damage = queue.Dequeue();
                ReceiveBossDamage(damage.Sender, scene, id, damage.Amount, damage.Defeated, damage.Sound);
            }
        }

        private static bool UsesLiveClip(Enemy actor) =>
            (BossChoreographySync.Covers(actor) || actor is Perpetua or Gameplay.GameControllers.Bosses.Isidora.HomingBonfire) &&
            actor is not Gameplay.GameControllers.Bosses.BejeweledSaint.BejeweledSaintHead &&
            actor is not Gameplay.GameControllers.Bosses.Crisanta.Crisanta;

        private static void ApplyChoreographedPose(Enemy actor, BossState state)
        {
            if (actor.Dead || !actor.gameObject.activeInHierarchy || (state.Visual & 2) == 0)
                return;

            actor.transform.SetPositionAndRotation(state.Position, state.Rotation);
            if (actor.SpriteRenderer != null && (state.Visual & 8) != 0)
            {
                actor.SpriteRenderer.flipX = (state.Visual & 1) != 0;
                actor.SpriteRenderer.enabled = (state.Visual & 4) != 0;
                if (state.Rate != 0f && EnemySpritePlayback.TryBossSprite(actor.Animator, actor.SpriteRenderer,
                        state.AnimationHash, state.AnimationTime, out var sprite))
                    actor.SpriteRenderer.sprite = sprite;
            }
            // Native animation events drive attacks, transitions and exits. The replayed
            // action and damage calls own the Animator and HP during these encounters.
        }

        private static void ApplyPartPose(BossChoreographySync.BossPart part, BossState state)
        {
            if (part.MirrorLocalScale)
            {
                part.Transform.localScale = state.Position;
                bool active = (state.Visual & 2) != 0;
                if (part.Transform.gameObject.activeSelf != active)
                    part.Transform.gameObject.SetActive(active);
                return;
            }

            if (part.Transform.gameObject.activeInHierarchy && (state.Visual & 2) != 0)
                part.Transform.SetPositionAndRotation(state.Position, state.Rotation);
            if (part.Sprite != null && (state.Visual & 8) != 0)
            {
                part.Sprite.flipX = (state.Visual & 1) != 0;
                part.Sprite.enabled = (state.Visual & (2 | 4)) == (2 | 4);
            }
            var animator = part.Animator;
            if (part.Suffix == SierpesSync.TailPartSuffix && animator != null && animator.isActiveAndEnabled &&
                state.AnimationHash != 0 && animator.HasState(0, state.AnimationHash))
            {
                var local = animator.GetCurrentAnimatorStateInfo(0);
                if (local.fullPathHash != state.AnimationHash ||
                    Mathf.Abs(local.normalizedTime - state.AnimationTime) > ANIMATION_CORRECTION_THRESHOLD)
                    animator.Play(state.AnimationHash, 0, state.AnimationTime);
            }
        }

        private BossFightManager FindDamageEncounter(string scene, ref string id, Entity entity)
        {
            var fight = FindFight(scene, id);
            if (fight != null && fight.Boss == entity)
                return fight;
            if (entity is Perpetua || entity is Gameplay.GameControllers.Bosses.PontiffSword.PontiffSword)
            {
                fight = entity is Perpetua perpetva ? EsdrasSync.FindPartnerFight(perpetva) : FindPartnerEncounter((Enemy)entity);
                if (fight?.Boss != null)
                {
                    id = GetPartnerId(GetBossId(fight.Boss));
                    return fight;
                }
            }
            return null;
        }

        private static BossFightManager FindDamageEncounter(string scene, string id, out Enemy actor)
        {
            const string suffix = ":partner";
            bool partner = id.EndsWith(suffix, StringComparison.Ordinal);
            var fight = FindFight(scene, partner ? id.Substring(0, id.Length - suffix.Length) : id);
            actor = fight == null ? null : partner ? BossChoreographySync.GetPartner(fight.Boss) : fight.Boss;
            return fight;
        }

        private static bool FightIsDefeated(BossFightManager fight, string scene, string bossId)
        {
            var boss = fight.Boss;
            return (boss != null && (boss.Dead || boss.CurrentLife <= 0f)) ||
                (bossId == Protocol.WardenBossId && IsDefeatedWardenRoom(scene));
        }

        private static bool IsFightInRoom(BossFightManager fight, string scene) =>
            fight != null && fight.gameObject.scene.isLoaded &&
            BreakableSyncManager.IsRoomLayer(scene, fight.gameObject.scene.name);

        internal static BossFightManager FindFight(string scene, string bossId)
        {
            if (scene != GetCurrentScene())
                return null;

            foreach (BossFightManager fight in BossSceneIndex.Fights(scene))
            {
                Enemy boss = fight != null ? fight.Boss : null;
                if (IsFightInRoom(fight, scene) && boss != null && GetBossId(boss) == bossId)
                    return fight;
            }
            return null;
        }

        private void RequestHostStart(string key, string scene, string bossId)
        {
            if (bossId == Protocol.WardenBossId && IsDefeatedWardenRoom(scene))
            {
                if (_pendingBossRequests.Remove(key))
                    Main.Multiplayer.NotificationManager.HideBossWaitNotification();
                return;
            }

            if (HasPlayedGuestIntro(scene, bossId) || _hostAuthorizedGuestFights.Contains(key))
                return;
            if (_pendingBossRequests.TryGetValue(key, out float requestedAt) &&
                Time.unscaledTime - requestedAt < 2f)
                return;

            _pendingBossRequests[key] = Time.unscaledTime;
            Main.Multiplayer.NetworkManager.SendBossFightRequest(scene, bossId);
            ModLog.Info($"Requested host to start boss fight {bossId} in {scene}");
        }

        private void SetBossTarget(string key, Enemy boss)
        {
            if (boss == null || Core.Logic?.Penitent == null)
                return;

            List<GameObject> targets = new();
            foreach (Players.OtherPlayerScript player in Main.Multiplayer.OtherPlayerManager.AllActivePlayers)
            {
                if (player == null || player.IsDead)
                    continue;
                targets.Add(player.gameObject);
            }
            Entity localPlayer = Core.Logic.Penitent;
            if (localPlayer != null && !localPlayer.Dead && localPlayer.CurrentLife > 0)
                targets.Add(localPlayer.gameObject);

            if (targets.Count == 0)
            {
                _bossTargetCycles.Remove(key);
                boss.Target = null;
                return;
            }

            if (!_bossTargetCycles.TryGetValue(key, out BossTargetCycle cycle) ||
                cycle.Target == null || !targets.Contains(cycle.Target) ||
                Time.unscaledTime >= cycle.NextSwitchTime)
            {
                int nextIndex = cycle.Target == null ? 0 : (targets.IndexOf(cycle.Target) + 1) % targets.Count;
                if (nextIndex < 0)
                    nextIndex = 0;
                GameObject nextTarget = targets[nextIndex];
                cycle = new BossTargetCycle(nextTarget, Time.unscaledTime + BOSS_TARGET_DURATION);
                _bossTargetCycles[key] = cycle;
                ModLog.Info($"Boss {key} target changed to {nextTarget.name}");
            }

            boss.Target = cycle.Target;
        }

        private void IncludeRemotePlayersInBossHitMasks(Enemy boss)
        {
            if (boss == null)
                return;

            int playerLayers = 0;
            foreach (Players.OtherPlayerScript player in Main.Multiplayer.OtherPlayerManager.AllActivePlayers)
                if (player != null)
                    playerLayers |= 1 << player.gameObject.layer;
            if (playerLayers == 0)
                return;

            // Include inactive children even before their first Awake.
            boss.GetComponentsInChildren(true, _childAttackAreas);
            foreach (var area in _childAttackAreas)
                IncludePlayerLayers(area, playerLayers);

            // Detached attacks (e.g. Elder Brother's leap) can change owner on reuse.
            // Recheck ownership instead of caching a permanent per-boss association.
            var areas = BossSceneIndex.AttackAreas();
            for (int i = areas.Count - 1; i >= 0; --i)
            {
                var area = areas[i];
                if (area == null)
                    areas.RemoveAt(i);
                else if (area.gameObject.activeInHierarchy && area.Entity == boss)
                    IncludePlayerLayers(area, playerLayers);
            }

            boss.GetComponentsInChildren(true, _bossAwareness);
            foreach (var awareness in _bossAwareness)
            {
                if (awareness == null)
                    continue;

                ContactFilter2D filter = awareness.playerFilter;
                int updatedMask = filter.layerMask.value | playerLayers;
                if (updatedMask != filter.layerMask.value)
                {
                    filter.layerMask = updatedMask;
                    filter.useLayerMask = true;
                    awareness.playerFilter = filter;
                    ModLog.Info($"Added remote player layers {playerLayers} to boss awareness mask");
                }
            }
        }

        private static void IncludePlayerLayers(AttackArea area, int layers)
        {
            if (area == null)
                return;
            int mask = area.enemyLayerMask.value;
            if ((mask & layers) == layers)
                return;
            area.enemyLayerMask = mask | layers;
            // The native contact filter is cached in Awake.
            AccessTools.Method(typeof(AttackArea), "SetContactFilter")?.Invoke(area, null);
            ModLog.Info($"Added remote player layers {layers} to boss attack mask: {area.name}");
        }

        private static BossFightManager FindNearestFight(Vector3 position)
        {
            BossFightManager nearest = null;
            float nearestDistance = float.MaxValue;
            foreach (BossFightManager fight in BossSceneIndex.Fights(GetCurrentScene()))
            {
                if (!IsFightInRoom(fight, GetCurrentScene()) || !fight.gameObject.activeInHierarchy || fight.Boss == null)
                    continue;
                float distance = (fight.transform.position - position).sqrMagnitude;
                if (distance < nearestDistance)
                {
                    nearest = fight;
                    nearestDistance = distance;
                }
            }
            return nearest;
        }

        private Entity ResolveBossForIntro(Component component)
        {
            if (component == null)
                return null;

            global::ElderBrotherIntroDummy elderIntro = component as global::ElderBrotherIntroDummy;
            if (elderIntro != null && elderIntro.elderBro != null)
                return elderIntro.elderBro.ElderBrother;

            if (component is Gameplay.GameControllers.Bosses.Crisanta.CrisantaBehaviour crisanta && crisanta.Crisanta != null)
                return crisanta.Crisanta;

            Entity parentBoss = component.GetComponentInParent<Entity>();
            if (parentBoss != null && IsCurrentBoss(parentBoss))
                return parentBoss;

            BossFightManager fight = FindNearestFight(component.transform.position);
            return fight != null ? fight.Boss : null;
        }

        internal static bool IsDefeatedWardenRoom(string scene) =>
            scene == Protocol.WardenScene && Core.Events?.GetFlag(Protocol.WardenDefeatedFlag) == true;

        private static string GetCurrentScene()
        {
            return Core.LevelManager?.currentLevel?.LevelName ?? string.Empty;
        }

        private static string MakeKey(string scene, string bossId) => scene + "|" + bossId;

        internal static string GetBossId(Entity entity)
        {
            string scene = GetCurrentScene();
            if (entity is Gameplay.GameControllers.Bosses.PietyMonster.PietyMonster && Protocol.IsTenPiedadRoom(scene))
                return Protocol.TenPiedadBossId;
            if (entity is TresAngustiasMaster && Protocol.IsThreeAnguishesRoom(scene))
                return ThreeAnguishesSync.BossId;
            if (entity is Gameplay.GameControllers.Bosses.BlindBaby.WickerWurm && Protocol.IsExpositoRoom(scene))
                return ExpositoGrabSync.BossId;

            string nativeId = string.IsNullOrEmpty(entity.Id) ? entity.EntityName : entity.Id;
            return BossChoreographySync.GetFightId(entity, nativeId);
        }

        private static string GetPartnerId(string bossId) => bossId + ":partner";

        private readonly struct PendingDamage
        {
            internal readonly string Sender, Sound;
            internal readonly float Amount;
            internal readonly bool Defeated;

            internal PendingDamage(string sender, float amount, bool defeated, string sound)
            {
                Sender = sender;
                Amount = amount;
                Defeated = defeated;
                Sound = sound;
            }
        }

        internal readonly struct BossState
        {
            public BossState(Vector3 position, Quaternion rotation,
                byte visual, int animationHash, float animationTime, float life, float receivedAt, string targetName, float stamp, float rate)
            {
                Position = position;
                Rotation = rotation;
                Visual = visual;
                Life = life;
                AnimationHash = animationHash;
                AnimationTime = animationTime;
                ReceivedAt = receivedAt;
                TargetName = targetName;
                Stamp = stamp;
                Rate = rate;
            }

            public Vector3 Position { get; }
            public Quaternion Rotation { get; }
            public byte Visual { get; }
            public float Life { get; }
            public string TargetName { get; }
            public float Stamp { get; }
            public float Rate { get; }
            public int AnimationHash { get; }
            public float AnimationTime { get; }
            public float ReceivedAt { get; }
        }

        private readonly struct PendingBossIntro
        {
            public PendingBossIntro(string playerName, string triggerId)
            {
                PlayerName = playerName;
                TriggerId = triggerId;
            }

            public string PlayerName { get; }
            public string TriggerId { get; }
        }

        private readonly struct PendingHostIntro
        {
            public PendingHostIntro(Component component, MethodInfo method, string triggerId, string bossId, string scene)
            {
                Component = component;
                Method = method;
                TriggerId = triggerId;
                BossId = bossId;
                Scene = scene;
            }

            public Component Component { get; }
            public MethodInfo Method { get; }
            public string TriggerId { get; }
            public string BossId { get; }
            public string Scene { get; }
        }

        private readonly struct BossTargetCycle
        {
            public BossTargetCycle(GameObject target, float nextSwitchTime)
            {
                Target = target;
                NextSwitchTime = nextSwitchTime;
            }

            public GameObject Target { get; }
            public float NextSwitchTime { get; }
        }

        internal const float StateSendInterval = 0.08f;
        private const float STATE_STALE_AFTER = 0.3f;
        private const float ANIMATION_CORRECTION_THRESHOLD = 0.15f;
        private const float BOSS_TARGET_DURATION = 12f;
        private const float BOSS_TARGET_AFTER_DAMAGE_DURATION = 18f;
    }
}
