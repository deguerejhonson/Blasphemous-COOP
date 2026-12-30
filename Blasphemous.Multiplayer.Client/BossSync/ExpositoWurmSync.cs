using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Client.Players;
using Blasphemous.Multiplayer.Common;
using Framework.Managers;
using Gameplay.GameControllers.Bosses.BlindBaby;
using Gameplay.GameControllers.Entities;
using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.BossSync;

[HarmonyPatch]
internal static class ExpositoWurmSync
{
    private const int PartsPerMessage = Protocol.ExpositoPosePartsPerMessage;
    private const int MaxParts = Protocol.ExpositoPoseMaxParts;
    private const int PartBytes = 11;
    private const float Interval = 0.05f;

    private sealed class Part
    {
        internal Transform Transform;
        internal SpriteRenderer Sprite;
        internal Vector2 From, To;
        internal float FromAngle, ToAngle;
        internal byte PreviousVisual, Visual;
        internal BossPlayback.PoseTrack Track;
        internal bool HasPose;
        internal bool WasEnabled, WasFlippedX, WasFlippedY;
        internal Vector3 OriginalScale;
    }

    private static readonly List<Part> Parts = new();
    private static readonly HashSet<Transform> Seen = new();
    private static readonly Dictionary<int, BossPlayback.PoseTrack> Pending = new();
    private static readonly AccessTools.FieldRef<BodyChainLink, SpriteRenderer> LinkSprite =
        AccessTools.FieldRefAccess<BodyChainLink, SpriteRenderer>("spr");
    private static WickerWurm _boss;
    private static float _nextPose;
    private static bool _hasPose;

    private static bool InRoom => Protocol.IsExpositoRoom(Core.LevelManager?.currentLevel?.LevelName);

    internal static bool IsAuthority(Entity owner) => owner is WickerWurm && InRoom &&
        EnemySync.IsRoomSyncActive && EnemySync.IsEncounterExecutor && Main.Multiplayer.SteamSessionManager.IsHost;

    internal static bool IsReplica(Entity owner) => owner is WickerWurm && InRoom &&
        EnemySync.IsRoomSyncActive && !EnemySync.IsEncounterExecutor && _hasPose;

    internal static OtherPlayerScript GetCombatGuestTarget(WickerWurm boss)
    {
        var multiplayer = Main.Multiplayer;
        if (!InRoom || multiplayer?.NetworkManager?.IsConnected != true ||
            multiplayer.SteamSessionManager?.IsHost != true || boss == null || boss.Dead || boss.Target == null)
            return null;

        var player = boss.Target.GetComponent<OtherPlayerScript>();
        return player != null && player.isActiveAndEnabled && !player.IsDead && player.Team == multiplayer.PlayerTeam
            ? player : null;
    }

    internal static WickerWurm AttackOwner(Component attack)
    {
        var behaviour = _boss != null ? _boss.Behaviour : null;
        return behaviour != null &&
            (attack == behaviour.shootingAttack || attack == behaviour.bouncingAttack || attack == behaviour.boomerangAttack)
            ? _boss : null;
    }

    internal static WickerWurm DamageOwner(Entity entity, GameObject source)
    {
        if (!InRoom)
            return null;
        if (entity is WickerWurm wurm)
            return wurm;
        if (entity is WickerWurmHeart heart)
            return heart.ownerWurm;
        return (UniversalProjectileSync.CurrentOwner ?? UniversalProjectileSync.GetHitOwner(source)) as WickerWurm;
    }

    internal static void Update(WickerWurm boss)
    {
        if (!InRoom || !EnemySync.IsRoomSyncActive || boss == null || boss.Dead || boss.Behaviour?.ChainMaster == null)
            return;

        bool host = IsAuthority(boss);
        if (!host && EnemySync.IsEncounterExecutor)
            return;
        if (_boss != boss || Parts.Count == 0)
        {
            Parts.Clear();
            Seen.Clear();
            _boss = boss;
            _hasPose = false;
            _nextPose = 0f;
            AddPart(boss.transform, boss.SpriteRenderer);
            AddChain(boss.Behaviour.ChainMaster);
            AddTail(boss.Behaviour.tailAttack);
            AddTail(boss.Behaviour.tailAttackTop);
            Seen.Clear();
            if (host)
                ModLog.Info($"[CoopDiag][Exposito Wurm] capture parts={Parts.Count}");
        }

        float now = Time.unscaledTime;
        if (host)
        {
            if (now >= _nextPose)
            {
                _nextPose = BossPlayback.NextCapture(_nextPose, now, Interval);
                SendPose();
            }
            return;
        }

        bool firstPose = !_hasPose;
        foreach (var message in Pending)
            while (message.Value.TryTake(out var bytes))
                ApplyPacket(message.Key, bytes, message.Value);
        if (firstPose && _hasPose)
            ModLog.Info($"[CoopDiag][Exposito Wurm] applied host pose parts={Parts.Count}");
        foreach (var part in Parts)
        {
            if (!part.HasPose || part.Transform == null)
                continue;
            float progress = part.Track.Progress;
            byte visual = progress >= 1f ? part.Visual : part.PreviousVisual;
            if ((part.From - part.To).sqrMagnitude > 25f && progress < 1f) progress = 0f;
            Vector2 position = Vector2.Lerp(part.From, part.To, progress);
            part.Transform.SetPositionAndRotation(new Vector3(position.x, position.y, part.Transform.position.z),
                Quaternion.Euler(0f, 0f, Mathf.LerpAngle(part.FromAngle, part.ToAngle, progress)));
            Vector3 scale = part.OriginalScale;
            scale.x = Mathf.Abs(scale.x) * ((visual & 8) != 0 ? -1f : 1f);
            scale.y = Mathf.Abs(scale.y) * ((visual & 16) != 0 ? -1f : 1f);
            part.Transform.localScale = scale;
            if (part.Sprite != null)
            {
                part.Sprite.flipX = (visual & 1) != 0;
                part.Sprite.flipY = (visual & 2) != 0;
                part.Sprite.enabled = (visual & 4) != 0;
            }
        }
    }

    private static void AddTail(WickerWurmTailAttack tail)
    {
        if (tail == null)
            return;
        AddChain(tail.tailMaster);
        if (tail.tailEnd != null)
            AddPart(tail.tailEnd.transform, LinkSprite(tail.tailEnd));
    }

    private static void AddChain(BodyChainMaster chain)
    {
        if (chain == null)
            return;
        AddPart(chain.transform, chain.spr);
        if (chain.links == null)
            return;
        foreach (var link in chain.links)
            if (link != null)
                AddPart(link.transform, LinkSprite(link));
    }

    private static void AddPart(Transform transform, SpriteRenderer sprite)
    {
        if (Parts.Count >= MaxParts)
            return;
        if (!Seen.Add(transform))
        {
            var existing = Parts.Find(item => item.Transform == transform);
            if (existing.Sprite == null)
                existing.Sprite = sprite;
            return;
        }
        // Insert parents first so applying a world-space pose to a parent cannot move an applied child.
        var part = new Part { Transform = transform, Sprite = sprite };
        int index = Parts.FindIndex(item => item.Transform.IsChildOf(transform));
        if (index < 0)
            Parts.Add(part);
        else
            Parts.Insert(index, part);
    }

    private static void SendPose()
    {
        for (int index = 0; index < Parts.Count; index += PartsPerMessage)
        {
            using (var bytes = new MemoryStream(PartsPerMessage * PartBytes))
            using (var writer = new BinaryWriter(bytes))
            {
                int end = Math.Min(index + PartsPerMessage, Parts.Count);
                for (int i = index; i < end; i++)
                {
                    var part = Parts[i];
                    Vector3 position = part.Transform != null ? part.Transform.position : Vector3.zero;
                    float angle = part.Transform != null ? part.Transform.eulerAngles.z : 0f;
                    writer.Write(position.x);
                    writer.Write(position.y);
                    writer.Write((ushort)Mathf.RoundToInt(Mathf.Repeat(angle, 360f) * (65535f / 360f)));
                    var sprite = part.Sprite;
                    byte visual = sprite == null ? (byte)0 : (byte)((sprite.flipX ? 1 : 0) | (sprite.flipY ? 2 : 0) |
                        (sprite.enabled && sprite.gameObject.activeInHierarchy ? 4 : 0));
                    if (part.Transform != null)
                    {
                        Vector3 scale = part.Transform.localScale;
                        if (scale.x < 0f)
                            visual |= 8;
                        if (scale.y < 0f)
                            visual |= 16;
                    }
                    writer.Write(visual);
                }
                BossPlayback.SendPacked(Protocol.ExpositoPoseMessage + "/" + index.ToString(CultureInfo.InvariantCulture) + "/", bytes.ToArray());
            }
        }
    }

    internal static void Receive(string[] parts)
    {
        if (!InRoom || parts.Length != 4 ||
            !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out int index) ||
            index >= MaxParts || index % PartsPerMessage != 0)
            return;
        if (!Pending.TryGetValue(index, out var track))
            Pending.Add(index, track = new BossPlayback.PoseTrack());
        track.Offer(parts[3], PartBytes, PartsPerMessage);
    }

    private static void ApplyPacket(int index, byte[] bytes, BossPlayback.PoseTrack track)
    {
        int count = (bytes.Length - 4) / PartBytes;
        if (index >= Parts.Count || count != Math.Min(PartsPerMessage, Parts.Count - index))
            return;
        using (var reader = new BinaryReader(new MemoryStream(bytes, 4, bytes.Length - 4)))
        {
            for (int i = index; i < index + count; i++)
            {
                var part = Parts[i];
                var position = new Vector2(reader.ReadSingle(), reader.ReadSingle());
                float angle = reader.ReadUInt16() * (360f / 65535f);
                byte visual = reader.ReadByte();
                if (float.IsNaN(position.x) || float.IsNaN(position.y) ||
                    float.IsInfinity(position.x) || float.IsInfinity(position.y))
                    continue;
                if (!part.HasPose && part.Transform != null)
                {
                    part.OriginalScale = part.Transform.localScale;
                    if (part.Sprite != null)
                    {
                        part.WasEnabled = part.Sprite.enabled;
                        part.WasFlippedX = part.Sprite.flipX;
                        part.WasFlippedY = part.Sprite.flipY;
                    }
                }
                part.From = part.HasPose ? part.To : position;
                part.FromAngle = part.HasPose ? part.ToAngle : angle;
                part.To = position;
                part.ToAngle = angle;
                part.PreviousVisual = part.HasPose ? part.Visual : visual;
                part.Visual = visual;
                part.Track = track;
                part.HasPose = true;
                _hasPose = true;
            }
        }
    }

    internal static void Clear()
    {
        foreach (var part in Parts)
        {
            if (!part.HasPose)
                continue;
            if (part.Transform != null)
                part.Transform.localScale = part.OriginalScale;
            if (part.Sprite != null)
            {
                part.Sprite.enabled = part.WasEnabled;
                part.Sprite.flipX = part.WasFlippedX;
                part.Sprite.flipY = part.WasFlippedY;
            }
        }
        Parts.Clear();
        Seen.Clear();
        Pending.Clear();
        _boss = null;
        _hasPose = false;
        _nextPose = 0f;
    }

    [HarmonyPatch]
    private static class AimAtCombatTarget
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            var behaviour = typeof(WickerWurmBehaviour);
            yield return AccessTools.DeclaredMethod(behaviour, "UpdateLookAtPlayer");
            yield return AccessTools.DeclaredMethod(behaviour, "AttackWithTailSting");
            yield return AccessTools.DeclaredMethod(behaviour, "QuickStingAttack");

            foreach (string name in new[] { "ShootBoomerangCoroutine", "TailStingCombo", "HeadBobCoroutine" })
            {
                var iterator = AccessTools.EnumeratorMoveNext(AccessTools.DeclaredMethod(behaviour, name));
                if (iterator != null && AccessTools.DeclaredField(iterator.DeclaringType, "$this")?.FieldType == behaviour)
                    yield return iterator;
            }
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            var penitent = AccessTools.PropertyGetter(typeof(LogicManager), "Penitent");
            var transform = AccessTools.PropertyGetter(typeof(Component), "transform");
            var choose = AccessTools.DeclaredMethod(typeof(AimAtCombatTarget), nameof(Choose));
            var ownerField = __originalMethod.DeclaringType == typeof(WickerWurmBehaviour)
                ? null : AccessTools.DeclaredField(__originalMethod.DeclaringType, "$this");

            // Native aim reads the local Penitent directly, including the Transform passed to the boomerang.
            CodeInstruction previous = null;
            foreach (var instruction in instructions)
            {
                yield return instruction;
                if (previous != null && previous.Calls(penitent) && instruction.Calls(transform))
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_0);
                    if (ownerField != null)
                        yield return new CodeInstruction(OpCodes.Ldfld, ownerField);
                    yield return new CodeInstruction(OpCodes.Call, choose);
                }
                previous = instruction;
            }
        }

        private static Transform Choose(Transform nativeTarget, WickerWurmBehaviour behaviour)
        {
            var guest = GetCombatGuestTarget(behaviour.WickerWurm);
            return guest != null ? guest.transform : nativeTarget;
        }
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(WickerWurmBehaviour), "LaunchRandomAction")]
    private static bool ChooseRandomLocalAttack(WickerWurmBehaviour __instance) => !IsReplica(__instance.WickerWurm);

    [HarmonyPrefix]
    [HarmonyPatch(typeof(WickerWurmBehaviour), "LaunchAction")]
    private static bool ChooseLocalAttack(WickerWurmBehaviour __instance) => !IsReplica(__instance.WickerWurm);

    [HarmonyPrefix]
    [HarmonyPatch(typeof(WickerWurmBehaviour), "OnShootPointTouched")]
    private static bool ShootFromLocalSpline(WickerWurmBehaviour __instance) => !IsReplica(__instance.WickerWurm);
}
