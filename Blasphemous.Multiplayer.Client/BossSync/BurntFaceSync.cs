using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Client.Audio;
using Blasphemous.Multiplayer.Client.Players;
using Blasphemous.Multiplayer.Common;
using Framework.Managers;
using Gameplay.GameControllers.Bosses.BurntFace;
using Gameplay.GameControllers.Bosses.BurntFace.AI;
using Gameplay.GameControllers.Bosses.BurntFace.Rosary;
using Gameplay.GameControllers.Enemies.Projectiles;
using Gameplay.GameControllers.Entities;
using Gameplay.GameControllers.Environment.Traps.Turrets;
using HarmonyLib;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.BossSync;

[HarmonyPatch]
internal static class BurntFaceSync
{
    private const float PoseInterval = 0.05f;
    private const int HandBytes = 12;
    private const string HeadCryCatalogKey = "BurntFaceAppear";
    private static readonly MethodInfo Rosary = AccessTools.DeclaredMethod(typeof(BurntFaceBehaviour), "IssueRosaryAttack");
    private static readonly MethodInfo Laser = AccessTools.DeclaredMethod(typeof(BurntFaceBehaviour), "IssueHomingLaser");
    private static readonly MethodInfo TripleLaser = AccessTools.DeclaredMethod(typeof(BurntFaceBehaviour), "IssueTripleHomingLaser");
    private static readonly MethodInfo Balls = AccessTools.DeclaredMethod(typeof(BurntFaceBehaviour), "IssueHomingBalls");
    private static readonly MethodInfo ReleaseHand = AccessTools.DeclaredMethod(typeof(BurntFaceBehaviour), "IssueReleaseSecondHand");
    private static readonly MethodInfo MoveHead = AccessTools.DeclaredMethod(typeof(BurntFaceBehaviour), "MoveHead");
    private static readonly AccessTools.FieldRef<BurntFaceRosaryBead, BurntFaceRosaryManager> BeadManager =
        AccessTools.FieldRefAccess<BurntFaceRosaryBead, BurntFaceRosaryManager>("_manager");

    private struct HandPose
    {
        internal Vector2 Position;
        internal float BeamAngle;
        internal byte Alpha;
        internal byte Flags;
    }

    private static readonly Queue<string[]> Commands = new();
    private static readonly HandPose[] Previous = new HandPose[2];
    private static readonly HandPose[] Latest = new HandPose[2];
    private static BurntFaceBehaviour _intro;
    private static BurntFace _boss;
    private static bool _introFinished;
    private static bool _headVisible;
    private static bool _hasPose;
    private static bool _eyes, _previousEyes;
    private static readonly BossPlayback.PoseTrack Timeline = new();
    private static float _nextSend;

    private static bool InRoom => Protocol.IsBurntFaceRoom(Core.LevelManager?.currentLevel?.LevelName) &&
        Main.Multiplayer?.NetworkManager?.IsConnected == true;

    internal static bool IntroRunning => InRoom && _intro != null && !_introFinished;

    internal static bool IsAuthority(Entity owner) => owner is BurntFace && InRoom &&
        EnemySync.IsRoomSyncActive && EnemySync.IsEncounterExecutor && Main.Multiplayer.SteamSessionManager.IsHost;

    internal static bool IsReplica(Entity owner) => owner is BurntFace && InRoom &&
        EnemySync.IsRoomSyncActive && !EnemySync.IsEncounterExecutor && _hasPose;

    [HarmonyPrefix]
    [HarmonyPatch(typeof(BurntFaceBehaviour), "StartBossFight")]
    private static bool StartNativeIntroOnce(BurntFaceBehaviour __instance) => !InRoom || _intro != __instance;

    [HarmonyPostfix]
    [HarmonyPatch(typeof(BurntFaceBehaviour), "IntroSequenceCoroutine")]
    private static void TrackNativeIntro(BurntFaceBehaviour __instance, ref IEnumerator __result)
    {
        if (!InRoom)
            return;
        if (_intro == __instance)
        {
            __result = EmptyIntro();
            return;
        }
        _intro = __instance;
        _introFinished = false;
        _headVisible = false;
        __result = CompleteIntro(__instance, __result);
    }

    private static IEnumerator EmptyIntro() { yield break; }

    private static IEnumerator CompleteIntro(BurntFaceBehaviour behaviour, IEnumerator original)
    {
        ModLog.Info("[CoopDiag][BurntFace] Native presentation started");
        yield return original;
        if (!InRoom || _intro != behaviour)
            yield break;
        _introFinished = true;
        Core.Input?.SetBlocker("BossBlock", false);
        ModLog.Info("[CoopDiag][BurntFace] Native presentation completed");
    }

    private static bool UsesLocalHeadCry(BurntFaceBehaviour behaviour) =>
        InRoom && behaviour != null &&
        (behaviour == _intro || IsAuthority(behaviour.BurntFace) || IsReplica(behaviour.BurntFace));

    [HarmonyPostfix]
    [HarmonyPatch(typeof(BurntFaceSt_Head), nameof(BurntFaceSt_Head.Enter))]
    private static void OnHeadAppears(BurntFaceBehaviour __0)
    {
        if (!UsesLocalHeadCry(__0) || _headVisible)
            return;
        _headVisible = true;
        PlayHeadCry(__0.BurntFace, IntroRunning ? "intro" : "reentry");
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(BurntFaceSt_Eyes), nameof(BurntFaceSt_Eyes.Enter))]
    private static void OnHeadHides(BurntFaceBehaviour __0)
    {
        if (!UsesLocalHeadCry(__0) || !_headVisible)
            return;
        _headVisible = false;
        PlayHeadCry(__0.BurntFace, "hide");
    }

    private static void PlayHeadCry(BurntFace boss, string transition)
    {
        if (boss == null || Core.Audio == null)
            return;
        try
        {
            // Both native animation events use this catalog key. The local state transition runs once,
            // while the guest animator can sample the reveal again when applying host snapshots.
            var sound = Core.Audio.CreateCatalogEvent(HeadCryCatalogKey, boss.transform.position);
            if (!sound.isValid())
            {
                ModLog.Warn($"[CoopDiag][BurntFace] Head cry unavailable on {transition}");
                return;
            }

            PlayerAudioSyncManager.ApplyEnemySpatialAudio(sound, boss.transform.position);
            FMOD.RESULT result = FMOD.RESULT.OK;
            try { EnemyNativeEventStart.PlayUnshared(() => result = sound.start()); }
            finally { sound.release(); }

            if (result != FMOD.RESULT.OK)
                ModLog.Warn($"[CoopDiag][BurntFace] Could not start head cry on {transition}: {result}");
            else if (transition == "intro")
                ModLog.Info("[CoopDiag][BurntFace] Played catalog cry at the first head reveal");
        }
        catch (Exception exception)
        {
            ModLog.Warn($"[CoopDiag][BurntFace] Could not play head cry on {transition}: {exception.Message}");
        }
    }

    [HarmonyPatch]
    private static class HeadAnimationAudio
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(BurntFaceAudio), nameof(BurntFaceAudio.PlayAppear));
            yield return AccessTools.DeclaredMethod(typeof(BurntFaceAudio), nameof(BurntFaceAudio.PlayDisappear));
        }

        private static bool Prefix(BurntFaceAudio __instance) =>
            !InRoom || EnemyNativeEffects.FindOwner(__instance) is not BurntFace boss || !UsesLocalHeadCry(boss.Behaviour);
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(BurntFaceBehaviour), "LaunchRandomAction")]
    private static bool ChooseLocalAttack(BurntFaceBehaviour __instance) =>
        !IntroRunning && !IsReplica(__instance.BurntFace);

    [HarmonyPrefix]
    [HarmonyPatch(typeof(BurntFaceBehaviour), "LaunchAction")]
    private static bool RunLocalAttack(BurntFaceBehaviour __instance) =>
        !IntroRunning && !IsReplica(__instance.BurntFace);

    [HarmonyPatch]
    private static class AimAtSelectedPlayer
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(BurntFaceBehaviour), "OnHandReachedLaserPosition");
            yield return AccessTools.DeclaredMethod(typeof(BurntFaceBehaviour), "OnHandReachedTripleLaserPosition");
            yield return AccessTools.DeclaredMethod(typeof(BurntFaceBehaviour), "GetDirToPenitent");
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var penitent = AccessTools.PropertyGetter(typeof(LogicManager), "Penitent");
            var transform = AccessTools.PropertyGetter(typeof(Component), "transform");
            var choose = AccessTools.DeclaredMethod(typeof(AimAtSelectedPlayer), nameof(Choose));
            CodeInstruction previous = null;
            foreach (var instruction in instructions)
            {
                yield return instruction;
                if (previous != null && previous.Calls(penitent) && instruction.Calls(transform))
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_0);
                    yield return new CodeInstruction(OpCodes.Call, choose);
                }
                previous = instruction;
            }
        }

        private static Transform Choose(Transform nativeTarget, BurntFaceBehaviour behaviour)
        {
            if (!InRoom || IntroRunning || !Main.Multiplayer.SteamSessionManager.IsHost ||
                behaviour.BurntFace == null || behaviour.BurntFace.Dead || behaviour.BurntFace.Target == null)
                return nativeTarget;

            var player = behaviour.BurntFace.Target.GetComponent<OtherPlayerScript>();
            return player != null && !player.IsDead && player.Team == Main.Multiplayer.PlayerTeam
                ? player.transform : nativeTarget;
        }
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(BossHomingLaserAttack), "UpdateAimingAngle")]
    private static bool AimLaserLocally(BossHomingLaserAttack __instance)
    {
        if (!IsReplica(_boss))
            return true;
        var behaviour = _boss.Behaviour;
        return __instance != behaviour?.firstHand?.targetedBeamAttack &&
            __instance != behaviour?.secondHand?.targetedBeamAttack;
    }

    internal static BurntFace AttackOwner(Component attack)
    {
        var behaviour = _boss != null ? _boss.Behaviour : null;
        return behaviour != null && (attack == behaviour.firstHand?.homingBallsLauncher ||
            attack == behaviour.secondHand?.homingBallsLauncher) ? _boss : null;
    }

    internal static BurntFace DamageOwner(Entity entity, GameObject source)
    {
        if (!InRoom)
            return null;
        if (entity is BurntFace face)
            return face;
        if (source != null && source.GetComponentInParent<BurntFaceBeamAttack>() is BurntFaceBeamAttack beam)
            return beam.BeamAttackOwner as BurntFace ?? _boss;
        return (UniversalProjectileSync.CurrentOwner ?? UniversalProjectileSync.GetHitOwner(source)) as BurntFace;
    }

    [HarmonyPatch]
    private static class RosaryProjectile
    {
        private static MethodBase TargetMethod() => AccessTools.DeclaredMethod(typeof(BasicTurret), "LaunchProjectile");

        private static bool Prefix(BasicTurret __instance, out Action<Projectile> __state)
        {
            __state = null;
            if (!InRoom)
                return true;
            var bead = __instance.GetComponentInParent<BurntFaceRosaryBead>();
            var owner = bead != null ? BeadManager(bead)?.owner : null;
            if (IsReplica(owner))
                return false;
            if (IsAuthority(owner))
            {
                __state = projectile => UniversalProjectileSync.ObserveBossProjectile(owner, projectile);
                __instance.onProjectileFired += __state;
            }
            return true;
        }

        private static void Finalizer(BasicTurret __instance, Action<Projectile> __state)
        {
            if (__state != null)
                __instance.onProjectileFired -= __state;
        }
    }

    internal static void Update(BurntFace boss)
    {
        if (boss == null || boss.Dead || boss.Behaviour == null || !InRoom)
            return;
        _boss = boss;
        if (IntroRunning || !EnemySync.IsRoomSyncActive)
            return;
        if (!IsAuthority(boss))
            while (Timeline.TryTake(out var bytes)) ReadPose(bytes);
        float now = Time.unscaledTime;
        if (IsAuthority(boss))
        {
            if (now >= _nextSend)
            {
                _nextSend = BossPlayback.NextCapture(_nextSend, now, PoseInterval);
                SendPose(boss.Behaviour);
            }
        }
        else if (IsReplica(boss))
        {
            while (Commands.Count > 0)
            {
                var command = Commands.Dequeue();
                try { PlayCommand(boss.Behaviour, command); }
                catch (TargetInvocationException exception)
                {
                    ModLog.Warn($"[CoopDiag][BurntFace] Could not replay {command[2]}: {exception.GetBaseException().Message}");
                }
            }
            float progress = Timeline.Progress;
            ApplyHand(boss.Behaviour.firstHand, 0, progress);
            ApplyHand(boss.Behaviour.secondHand, 1, progress);
            var eyes = boss.Behaviour.eyesGameObject;
            bool visible = progress >= 1f ? _eyes : _previousEyes;
            if (eyes != null && eyes.activeSelf != visible)
                eyes.SetActive(visible);
        }
    }

    private static void SendPose(BurntFaceBehaviour behaviour)
    {
        using (var bytes = new MemoryStream(2 * HandBytes + 1))
        using (var writer = new BinaryWriter(bytes))
        {
            WriteHand(writer, behaviour.firstHand);
            WriteHand(writer, behaviour.secondHand);
            writer.Write(behaviour.eyesGameObject != null && behaviour.eyesGameObject.activeSelf);
            BossPlayback.SendPacked(Protocol.BurntFacePoseMessage + "/hands/", bytes.ToArray());
        }
    }

    private static void WriteHand(BinaryWriter writer, BurntFaceHandBehaviour hand)
    {
        Vector3 position = hand != null ? hand.transform.position : Vector3.zero;
        writer.Write(position.x);
        writer.Write(position.y);
        float angle = hand?.targetedBeamAttack != null ? hand.targetedBeamAttack.transform.eulerAngles.z : 0f;
        writer.Write((ushort)Mathf.RoundToInt(Mathf.Repeat(angle, 360f) * (65535f / 360f)));
        var sprite = hand?.spr;
        var muzzle = hand?.muzzleFlashAnimator;
        byte flags = sprite == null ? (byte)0 : (byte)((sprite.flipX ? 1 : 0) | (sprite.enabled ? 2 : 0));
        if (muzzle != null && muzzle.isActiveAndEnabled && muzzle.GetBool("ACTIVE"))
            flags |= 4;
        writer.Write(sprite != null ? (byte)Mathf.RoundToInt(Mathf.Clamp01(sprite.color.a) * 255f) : (byte)0);
        writer.Write(flags);
    }

    private static HandPose ReadHand(BinaryReader reader) => new()
    {
        Position = new Vector2(reader.ReadSingle(), reader.ReadSingle()),
        BeamAngle = reader.ReadUInt16() * (360f / 65535f),
        Alpha = reader.ReadByte(),
        Flags = reader.ReadByte()
    };

    private static void ApplyHand(BurntFaceHandBehaviour hand, int index, float progress)
    {
        if (hand == null)
            return;
        var next = Latest[index];
        var past = Previous[index];
        byte flags = progress >= 1f ? next.Flags : past.Flags;
        if ((past.Position - next.Position).sqrMagnitude > 25f && progress < 1f) progress = 0f;
        var position = Vector2.Lerp(past.Position, next.Position, progress);
        hand.transform.position = new Vector3(position.x, position.y, hand.transform.position.z);
        if (hand.spr != null)
        {
            var color = hand.spr.color;
            color.a = Mathf.Lerp(past.Alpha, next.Alpha, progress) / 255f;
            hand.spr.color = color;
            hand.spr.flipX = (flags & 1) != 0;
            hand.spr.enabled = (flags & 2) != 0;
        }
        if (hand.muzzleFlashAnimator != null && hand.muzzleFlashAnimator.isActiveAndEnabled)
            hand.SetMuzzleFlash((flags & 4) != 0);
        if (hand.targetedBeamAttack != null)
            hand.targetedBeamAttack.transform.rotation =
                Quaternion.Euler(0f, 0f, Mathf.LerpAngle(past.BeamAngle, next.BeamAngle, progress));
    }

    internal static void Receive(string[] parts)
    {
        if (!InRoom)
            return;
        if (parts[1] == Protocol.BurntFaceActionMessage)
        {
            if (parts.Length == 5)
                BossPlayback.ReceiveRoomEffect(parts, command =>
                {
                    if (InRoom && Commands.Count < 16) Commands.Enqueue(command);
                });
            return;
        }
        if (parts.Length != 4 || parts[2] != "hands")
            return;
        Timeline.Offer(parts[3], 2 * HandBytes + 1);
    }

    private static void ReadPose(byte[] bytes)
    {
        using (var reader = new BinaryReader(new MemoryStream(bytes, 4, bytes.Length - 4)))
        {
            var first = ReadHand(reader);
            var second = ReadHand(reader);
            if (!IsFinite(first.Position) || !IsFinite(second.Position))
                return;
            Previous[0] = _hasPose ? Latest[0] : first;
            Previous[1] = _hasPose ? Latest[1] : second;
            Latest[0] = first;
            Latest[1] = second;
            _previousEyes = _eyes;
            _eyes = reader.ReadBoolean();
            if (!_hasPose) _previousEyes = _eyes;
        }
        if (!_hasPose)
            ModLog.Info("[CoopDiag][BurntFace] Received both hand poses");
        _hasPose = true;
    }

    private static bool IsFinite(Vector2 point) =>
        !float.IsInfinity(point.x) && !float.IsNaN(point.x) &&
        !float.IsInfinity(point.y) && !float.IsNaN(point.y);

    private static void PlayCommand(BurntFaceBehaviour behaviour, string[] parts)
    {
        if (parts[2] == "release")
        {
            ReleaseHand.Invoke(behaviour, null);
            return;
        }
        if (parts[2] == "move")
        {
            if (int.TryParse(parts[3], out int position) && position >= 0 && position <= 2 &&
                InteractableSoundSync.TryNumber(parts[4], out float delay) && delay >= 0f && delay <= 10f)
                MoveHead.Invoke(behaviour, new object[] { (BOSS_POSITIONS)position, delay });
            return;
        }
        var hand = parts[3] == "0" ? behaviour.firstHand : parts[3] == "1" ? behaviour.secondHand : null;
        if (hand == null)
            return;
        switch (parts[2])
        {
            case "rosary":
                if (parts[4] == "CROSS" || parts[4] == "CIRCLE" || parts[4] == "SWEEP" || parts[4] == "INVERTED_CIRCLE")
                    Rosary.Invoke(behaviour, new object[] { hand, parts[4] });
                break;
            case "laser": Laser.Invoke(behaviour, new object[] { hand }); break;
            case "triple": TripleLaser.Invoke(behaviour, new object[] { hand }); break;
            case "balls": Balls.Invoke(behaviour, new object[] { hand }); break;
        }
    }

    private static void SendAction(BurntFaceBehaviour behaviour, string action, string first, string second)
    {
        if (IsAuthority(behaviour.BurntFace))
            BossPlayback.SendRoomEffect(Protocol.BurntFaceActionMessage + "/" + action + "/" + first + "/" + second);
    }

    private static void SendHand(BurntFaceBehaviour behaviour, BurntFaceHandBehaviour hand, string action, string value = "-")
    {
        if (hand != null && (hand == behaviour.firstHand || hand == behaviour.secondHand))
            SendAction(behaviour, action, hand == behaviour.firstHand ? "0" : "1", value);
    }

    [HarmonyPrefix, HarmonyPatch(typeof(BurntFaceBehaviour), "IssueRosaryAttack")]
    private static void SendRosary(BurntFaceBehaviour __instance, BurntFaceHandBehaviour __0, string __1) =>
        SendHand(__instance, __0, "rosary", __1);

    [HarmonyPrefix, HarmonyPatch(typeof(BurntFaceBehaviour), "IssueHomingLaser")]
    private static void SendLaser(BurntFaceBehaviour __instance, BurntFaceHandBehaviour __0) =>
        SendHand(__instance, __0, "laser");

    [HarmonyPrefix, HarmonyPatch(typeof(BurntFaceBehaviour), "IssueTripleHomingLaser")]
    private static void SendTripleLaser(BurntFaceBehaviour __instance, BurntFaceHandBehaviour __0) =>
        SendHand(__instance, __0, "triple");

    [HarmonyPrefix, HarmonyPatch(typeof(BurntFaceBehaviour), "IssueHomingBalls")]
    private static void SendBalls(BurntFaceBehaviour __instance, BurntFaceHandBehaviour __0) =>
        SendHand(__instance, __0, "balls");

    [HarmonyPrefix, HarmonyPatch(typeof(BurntFaceBehaviour), "IssueReleaseSecondHand")]
    private static void SendReleaseHand(BurntFaceBehaviour __instance) =>
        SendAction(__instance, "release", "-", "-");

    [HarmonyPrefix, HarmonyPatch(typeof(BurntFaceBehaviour), "MoveHead")]
    private static void SendMoveHead(BurntFaceBehaviour __instance, BOSS_POSITIONS __0, float __1) =>
        SendAction(__instance, "move", ((int)__0).ToString(CultureInfo.InvariantCulture),
            __1.ToString("R", CultureInfo.InvariantCulture));

    internal static void ClearMotion()
    {
        _boss = null;
        Timeline.Clear();
        _hasPose = false;
        _eyes = false;
        _nextSend = 0f;
        Commands.Clear();
    }

    internal static void ClearRoom()
    {
        bool releaseBlock = _intro != null && !_introFinished;
        _intro = null;
        _introFinished = false;
        _headVisible = false;
        ClearMotion();
        if (releaseBlock)
            Core.Input?.SetBlocker("BossBlock", false);
    }
}
