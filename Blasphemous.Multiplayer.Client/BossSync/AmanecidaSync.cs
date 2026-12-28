using System.Collections.Generic;
using System.Reflection;
using Blasphemous.Multiplayer.Client.Players;
using Framework.Managers;
using Gameplay.GameControllers.Bosses.Amanecidas;
using Gameplay.GameControllers.Bosses.BossFight;
using Gameplay.GameControllers.Enemies.Framework.IA;
using HarmonyLib;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.BossSync;

internal static class AmanecidaSync
{
    private static readonly Dictionary<string, HashSet<PlayerStatus>> ReadyGuests = new();
    private static readonly Dictionary<string, float> NextReady = new();
    private static readonly HashSet<BossFightManager> DeferredStarts = new();
    internal const string ArenaStateSuffix = ":laudes-arena";

    private struct ArenaState
    {
        internal AmanecidasAnimatorInyector.AMANECIDA_WEAPON Weapon;
        internal AmanecidaArena.WEAPON_FIGHT_PHASE Phase;
        internal Vector2 Origin;
        internal float Shield;
        internal long ReceiveOrder;
    }

    private static readonly Dictionary<Amanecidas, ArenaState> NativeArenas = new();
    private static readonly Dictionary<string, ArenaState> RemoteArenas = new();
    private static readonly HashSet<Amanecidas> RecoveredArenas = new();
    private static readonly AccessTools.FieldRef<LaudesArena, AmanecidaArena> ActiveArena =
        AccessTools.FieldRefAccess<LaudesArena, AmanecidaArena>("prevArena");
    private static readonly AccessTools.FieldRef<AmanecidasBehaviour, AmanecidaArena.WEAPON_FIGHT_PHASE> BowPhase =
        AccessTools.FieldRefAccess<AmanecidasBehaviour, AmanecidaArena.WEAPON_FIGHT_PHASE>("laudesBowFightPhase");
    private static readonly AccessTools.FieldRef<Amanecidas, float> ShieldLife =
        AccessTools.FieldRefAccess<Amanecidas, float>("shieldCurrentHP");
    private static readonly AccessTools.FieldRef<Amanecidas, float> ShieldMaxLife =
        AccessTools.FieldRefAccess<Amanecidas, float>("shieldMaxHP");
    private static readonly AccessTools.FieldRef<Amanecidas, AmanecidaShield> ShieldVisual =
        AccessTools.FieldRefAccess<Amanecidas, AmanecidaShield>("shield");
    private static readonly MethodInfo BreakShield = AccessTools.DeclaredMethod(typeof(Amanecidas), "BreakShield");
    private static readonly FieldInfo ChangeWeapon = AccessTools.DeclaredField(typeof(AmanecidasBehaviour), "changeWeapon_EA");
    private static readonly FieldInfo MoveBounds = AccessTools.DeclaredField(typeof(AmanecidasBehaviour), "moveBattleBounds_EA");

    internal static void ClearRoom()
    {
        ReadyGuests.Clear();
        NextReady.Clear();
        DeferredStarts.Clear();
        NativeArenas.Clear();
        RemoteArenas.Clear();
        RecoveredArenas.Clear();
    }

    internal static bool CanReleaseCombat(BossFightManager fight)
    {
        var multiplayer = Main.Multiplayer;
        if (multiplayer?.NetworkManager.IsConnected != true || fight?.Boss is not Amanecidas boss || fight.IsFightStarted)
            return true;
        if (!BossNativePresentation.HasFinished(boss) || BossNativePresentation.IsPlaying(boss))
            return false;

        string scene = Core.LevelManager?.currentLevel?.LevelName;
        string id = BossSyncManager.GetBossId(boss);
        if (string.IsNullOrEmpty(scene) || string.IsNullOrEmpty(id))
            return false;
        if (!multiplayer.SteamSessionManager.IsHost)
        {
            if (!multiplayer.BossSyncManager.HasHostCombatAuthorization(fight) &&
                (!NextReady.TryGetValue(id, out float retryAt) || Time.unscaledTime >= retryAt))
            {
                multiplayer.NetworkManager.SendBossProximityReady(scene, id, true);
                NextReady[id] = Time.unscaledTime + 1f;
            }
            return true;
        }

        ReadyGuests.TryGetValue(id, out var ready);
        foreach (var player in multiplayer.OtherPlayerManager.AllConnectedPlayers)
        {
            if (player == null || player.Team != multiplayer.PlayerTeam)
                continue;
            bool dead = multiplayer.WorldResetManager.IsTeammateDead(player.Name);
            if (player.CurrentScene != scene || player.IsWatchingOtherRoom || dead)
            {
                ready?.Remove(player);
                if (!dead)
                    return false;
            }
            else if (ready?.Contains(player) != true)
                return false;
        }
        return true;
    }

    internal static void ReceiveReady(string playerName, string scene, string id, bool ready)
    {
        var multiplayer = Main.Multiplayer;
        if (!multiplayer.SteamSessionManager.IsHost || scene != Core.LevelManager?.currentLevel?.LevelName ||
            BossSyncManager.FindFight(scene, id)?.Boss is not Amanecidas)
            return;
        var player = multiplayer.OtherPlayerManager.FindConnectedPlayer(playerName);
        if (player == null || player.Team != multiplayer.PlayerTeam || player.CurrentScene != scene ||
            player.IsWatchingOtherRoom)
            return;

        if (!ReadyGuests.TryGetValue(id, out var players))
            ReadyGuests.Add(id, players = new HashSet<PlayerStatus>());
        if (ready)
            players.Add(player);
        else
            players.Remove(player);
    }

    internal static void UpdateBeforeCombat(BossFightManager fight)
    {
        if (fight.Boss is not Amanecidas || fight.IsFightStarted || !CanReleaseCombat(fight) ||
            !DeferredStarts.Contains(fight) || !Main.Multiplayer.BossSyncManager.CanStartArena(fight))
            return;
        var spawner = fight.GetComponent<AmanecidasFightSpawner>();
        if (spawner != null)
            spawner.StartAmanecidaFight();
    }

    internal static void SendArenaState(string scene, string id, Amanecidas boss)
    {
        var behaviour = boss.Behaviour;
        if (behaviour == null || !NativeArenas.TryGetValue(boss, out var state) ||
            ChangeWeapon.GetValue(behaviour) is EnemyAction { Finished: false } ||
            MoveBounds.GetValue(behaviour) is EnemyAction { Finished: false })
            return;
        byte visual = (byte)((int)state.Weapon | ((int)state.Phase << 3));
        Main.Multiplayer.NetworkManager.SendBossState(scene, id + ArenaStateSuffix, state.Origin,
            Quaternion.identity, visual, 0, 0f, ShieldLife(boss), string.Empty);
    }

    internal static void ReceiveArenaState(string id, Vector2 origin, byte visual, float shield)
    {
        int weapon = visual & 7, phase = visual >> 3;
        if (weapon > (int)AmanecidasAnimatorInyector.AMANECIDA_WEAPON.SWORD ||
            phase > (int)AmanecidaArena.WEAPON_FIGHT_PHASE.THIRD || shield < 0f)
            return;

        RemoteArenas[id] = new ArenaState
        {
            Weapon = (AmanecidasAnimatorInyector.AMANECIDA_WEAPON)weapon,
            Phase = (AmanecidaArena.WEAPON_FIGHT_PHASE)phase,
            Origin = origin,
            Shield = shield,
            ReceiveOrder = BossChoreographySync.LastReceivedAction
        };
    }

    internal static bool ApplyArenaState(string id, BossFightManager fight)
    {
        if (fight.Boss is not Amanecidas boss || boss.LaudesArena == null || RecoveredArenas.Contains(boss))
            return true;
        if (!RemoteArenas.TryGetValue(id, out var state))
            return false;

        var behaviour = boss.Behaviour;
        if (behaviour == null)
            return false;
        bool arenaChanged = !NativeArenas.TryGetValue(boss, out var current) || current.Weapon != state.Weapon ||
            current.Phase != state.Phase || current.Origin != state.Origin;
        if (arenaChanged)
        {
            if (behaviour.currentWeapon != state.Weapon)
            {
                behaviour.SetWeapon(state.Weapon);
                behaviour.ShowCurrentWeapon(true);
            }
            bool first = state.Phase == AmanecidaArena.WEAPON_FIGHT_PHASE.FIRST;
            boss.SetLaudesArena(boss.LaudesArena, state.Origin, !first);
            var arena = ActiveArena(boss.LaudesArena);
            if (!first && arena != null)
                arena.ActivateArena(boss, state.Origin, false, state.Phase);
            if (state.Weapon == AmanecidasAnimatorInyector.AMANECIDA_WEAPON.BOW)
                BowPhase(behaviour) = state.Phase;
        }

        // Preserve attacks received after the checkpoint and avoid applying shield damage twice.
        BossChoreographySync.DiscardThroughArenaState(id, state.ReceiveOrder, arenaChanged);
        RestoreShield(boss, state.Shield);
        RecoveredArenas.Add(boss);
        RemoteArenas.Remove(id);
        return true;
    }

    private static void RestoreShield(Amanecidas boss, float life)
    {
        var shield = ShieldVisual(boss);
        float maximum = ShieldMaxLife(boss);
        if (shield == null || maximum <= 0f || Mathf.Approximately(ShieldLife(boss), life))
            return;

        if (life <= 0f)
            BreakShield.Invoke(boss, null);
        else if (ShieldLife(boss) <= 0f)
            boss.ActivateShield();
        ShieldLife(boss) = Mathf.Clamp(life, 0f, maximum);
        if (life > 0f)
            shield.SetDamagePercentage(ShieldLife(boss) / maximum);
    }

    [HarmonyPatch(typeof(AmanecidaArena), nameof(AmanecidaArena.ActivateArena))]
    private static class NativeArena
    {
        private static void Postfix(Amanecidas __0, Vector2 __1, bool __2,
            AmanecidaArena.WEAPON_FIGHT_PHASE __3)
        {
            if (Main.Multiplayer?.NetworkManager.IsConnected != true || __2 || __0?.LaudesArena == null ||
                __0.Behaviour == null)
                return;
            NativeArenas[__0] = new ArenaState { Weapon = __0.Behaviour.currentWeapon, Phase = __3, Origin = __1 };
        }
    }

    [HarmonyPatch(typeof(AmanecidasFightSpawner), nameof(AmanecidasFightSpawner.StartAmanecidaFight))]
    private static class NativeStart
    {
        private static bool Prefix(AmanecidasFightSpawner __instance)
        {
            var multiplayer = Main.Multiplayer;
            if (multiplayer?.NetworkManager.IsConnected != true)
                return true;
            var fight = __instance.GetComponent<BossFightManager>();
            if (fight?.Boss is not Amanecidas)
                return true;
            if (fight.IsFightStarted)
                return false;
            if (CanReleaseCombat(fight) && multiplayer.BossSyncManager.CanStartArena(fight))
            {
                DeferredStarts.Remove(fight);
                return true;
            }
            DeferredStarts.Add(fight);
            return false;
        }
    }
}
