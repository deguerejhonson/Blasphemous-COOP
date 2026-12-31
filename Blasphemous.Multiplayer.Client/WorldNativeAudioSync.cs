using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using Blasphemous.Multiplayer.Client.Audio;
using Blasphemous.Multiplayer.Common;
using FMOD.Studio;
using Framework.Managers;
using Gameplay.GameControllers.Penitent;
using HarmonyLib;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Blasphemous.Multiplayer.Client;

internal static class WorldNativeAudioSync
{
    private const string LevelEffects = "event:/SFX/Level/";
    internal const string EventIdPrefix = Protocol.WorldAudioEventIdPrefix;
    internal const int EventKeyLength = 18;
    private static readonly Dictionary<string, string[]> Emitters = new()
    {
        ["Gameplay.GameControllers.Environment.Elevator.Elevator"] = new[] { "PlayMotionSound", "PlayElevatorActivation" },
        ["Gameplay.GameControllers.Environment.MovingPlatforms.StraightMovingPlatform"] = new[] { "PlayMovementLoopFx", "PlayMovementStopFx" },
        ["Gameplay.GameControllers.Environment.MovingPlatforms.WaypointsMovingPlatform"] = new[] { "PlayMovementLoopFx", "PlayMovementStopFx" },
        ["Gameplay.GameControllers.Environment.Traps.FireTrap.ElmFireTrapAudio"] = new[] { "PlayShot", "PlayIn", "PlayOut", "PlayIdle", "PlayCharge" },
        ["Gameplay.GameControllers.Environment.Traps.Turrets.BasicTurret"] = new[] { "PlayShoot" },
        ["Tools.Level.Actionables.BasicTrap"] = new[] { "Update", "OnTrapRetreat", "OnAnticipationEnd" },
        ["Tools.Level.Actionables.Gate"] = new[] { "PlayAudio" },
        ["Tools.Level.Actionables.TriggerReceiver"] = new[] { "Use" },
        ["Tools.Level.Actionables.ActionableLadder"] = new[] { "Open" },
        ["Tools.Level.Actionables.BreakableWall"] = new[] { "PlayBreakSound" },
        ["Tools.Level.Actionables.DestroyableBridge"] = new[] { "PlaySound" },
        ["Tools.Level.Interactables.Lever"] = new[] { "PlayAudio" }
    };
    private static readonly string[] RestoredTypes =
    {
        "Tools.Level.Actionables.Gate", "Tools.Level.Actionables.ActionableLadder",
        "Tools.Level.Actionables.BreakableWall", "Tools.Level.Actionables.DestroyableBridge"
    };

    private static readonly Dictionary<Type, FieldInfo[]> LoopFields = new();
    private static readonly Dictionary<Transform, ulong> Sources = new();
    private static Context _current;

    internal struct Context
    {
        internal Transform Emitter;
        internal ulong? Source;
        internal Vector3 Point;
        internal bool FromPlayMaker;
        internal bool Silent;
        internal bool ShareTransient;
    }

    internal static Context CaptureDelayed()
    {
        var context = _current;
        if (context.Emitter != null)
        {
            context.Source = GetSource(context.Emitter);
            context.Point = context.Emitter.position;
        }
        return context;
    }

    internal static bool HasContext(Context context) =>
        context.Emitter != null || context.Source.HasValue || context.Silent;

    internal static Context Set(Context context)
    {
        var previous = _current;
        _current = context;
        return previous;
    }

    internal static void Restore(Context context) => _current = context;

    internal static Context EnterPersistentRestore() => Enter(null, silent: true);

    internal static Context EnterPlayMaker(Transform emitter) => Enter(emitter, fromPlayMaker: true);
    internal static Context EnterEmitter(Transform emitter) => Enter(emitter);

    private static Context Enter(Transform emitter, bool fromPlayMaker = false, bool silent = false)
    {
        var previous = _current;
        if (silent)
        {
            if (Main.Multiplayer?.NetworkManager.IsConnected == true)
                _current.Silent = true;
            return previous;
        }

        if (EnemySync.CanShareAudio && emitter != null)
            _current = new Context
            {
                Emitter = emitter,
                FromPlayMaker = fromPlayMaker,
                Silent = previous.Silent,
                ShareTransient = !Main.Multiplayer.ProgressManager.CurrentlyUpdatingProgress &&
                    (!HasContext(previous) || previous.ShareTransient)
            };
        return previous;
    }

    private static bool IsWorldPath(string path, Context context)
    {
        if (string.IsNullOrEmpty(path))
            return false;
        if (!context.FromPlayMaker)
            return true;
        if (EnemyNativeEffects.Owner != null)
            return false;
        if (path.StartsWith("event:/SFX/Bosses/", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(path, "event:/SFX/DEMAKE/DElevatorEnd", StringComparison.OrdinalIgnoreCase))
            return true;
        return path.StartsWith(LevelEffects, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(path, LevelEffects + "GetItem", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(path, LevelEffects + "Teleporting", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(path, LevelEffects + "TeleportOut", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(path, LevelEffects + "PenitentKneel", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(path, LevelEffects + "Checkpoint Finish", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool SuppressRestoredOneShot(EventInstance sound) => _current.Silent && sound.isValid() &&
        sound.getDescription(out var description) == FMOD.RESULT.OK &&
        description.isOneshot(out bool oneShot) == FMOD.RESULT.OK && oneShot;

    internal static bool TrackNativeStart(EventInstance sound)
    {
        var context = _current;
        if ((context.Emitter == null && !context.Source.HasValue) || !EnemySync.CanShareAudio ||
            sound.getDescription(out var description) != FMOD.RESULT.OK ||
            description.getPath(out string path) != FMOD.RESULT.OK || !IsWorldPath(path, context) ||
            description.isOneshot(out bool oneShot) != FMOD.RESULT.OK)
            return false;
        if (!context.Silent || !oneShot)
            Track(sound, description, context.Emitter, path, alreadyPlaying: false,
                publish: !oneShot || context.ShareTransient, source: context.Source, fallbackPoint: context.Point);
        return true;
    }

    internal static void DiscoverLoops()
    {
        if (LoopFields.Count == 0)
        {
            foreach (string typeName in Emitters.Keys)
            {
                var type = AccessTools.TypeByName(typeName);
                if (type == null)
                    continue;
                var fields = new List<FieldInfo>();
                foreach (var field in AccessTools.GetDeclaredFields(type))
                    if (!field.IsStatic && field.FieldType == typeof(EventInstance))
                        fields.Add(field);
                if (fields.Count != 0)
                    LoopFields.Add(type, fields.ToArray());
            }
        }

        foreach (var entry in LoopFields)
            foreach (var item in Object.FindObjectsOfType(entry.Key))
            {
                if (item is not Component emitter)
                    continue;
                foreach (var field in entry.Value)
                    if (field.GetValue(emitter) is EventInstance sound && !EnemyLoopAudioSync.IsTracked(sound) &&
                        EnemyLoopAudioSync.IsPlaying(sound) && sound.getDescription(out var description) == FMOD.RESULT.OK &&
                        description.isOneshot(out bool oneShot) == FMOD.RESULT.OK && !oneShot &&
                        description.getPath(out string path) == FMOD.RESULT.OK && !string.IsNullOrEmpty(path))
                        Track(sound, description, emitter.transform, path, alreadyPlaying: true, publish: true);
            }
    }

    private static void Track(EventInstance sound, EventDescription description, Transform emitter, string path,
        bool alreadyPlaying, bool publish, ulong? source = null, Vector3? fallbackPoint = null)
    {
        string key = EventIdPrefix + Hash(source ?? GetSource(emitter), path).ToString("x16", CultureInfo.InvariantCulture);
        EnemyLoopAudioSync.TrackStarted(sound, description, emitter, path,
            alreadyPlaying: alreadyPlaying, mixLocally: true, worldKey: key, share: publish, worldOrigin: fallbackPoint);
    }

    private static ulong GetSource(Transform emitter)
    {
        if (!Sources.TryGetValue(emitter, out ulong source))
        {
            source = Hash(14695981039346656037UL, emitter.gameObject.scene.name);
            for (var node = emitter; node != null; node = node.parent)
            {
                source = Hash(source, node.name);
                int ordinal = 0;
                if (node.parent != null)
                {
                    for (int i = 0; i < node.GetSiblingIndex(); i++)
                        if (node.parent.GetChild(i).name == node.name)
                            ordinal++;
                }
                else if (node.gameObject.scene.IsValid())
                {
                    foreach (var root in node.gameObject.scene.GetRootGameObjects())
                    {
                        if (root == node.gameObject)
                            break;
                        if (root.name == node.name)
                            ordinal++;
                    }
                }
                source = Hash(source, ordinal.ToString(CultureInfo.InvariantCulture));
            }
            Sources[emitter] = source;
        }
        return source;
    }

    private static ulong Hash(ulong hash, string value)
    {
        unchecked
        {
            foreach (char character in value)
                hash = (hash ^ character) * 1099511628211UL;
            return (hash ^ 0xffff) * 1099511628211UL;
        }
    }

    internal static void ClearRoom()
    {
        Sources.Clear();
        _current = default;
    }

    [HarmonyPatch]
    private static class NativeEmission
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (var entry in Emitters)
            {
                var type = AccessTools.TypeByName(entry.Key);
                if (type == null)
                    continue;
                foreach (var method in AccessTools.GetDeclaredMethods(type))
                    if (!method.IsStatic && Array.IndexOf(entry.Value, method.Name) >= 0)
                        yield return method;
            }
        }

        private static void Prefix(Component __instance, out Context __state) => __state = Enter(__instance.transform);
        private static void Finalizer(Context __state) => Restore(__state);

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var rendererVisible = AccessTools.PropertyGetter(typeof(Renderer), nameof(Renderer.isVisible));
            var penitentVisible = AccessTools.Method(typeof(Penitent), "IsVisible", Type.EmptyTypes);
            var resolve = AccessTools.DeclaredMethod(typeof(NativeEmission), nameof(AllowAudioOutsideCamera));
            foreach (var instruction in instructions)
            {
                yield return instruction;
                if (instruction.operand is MethodInfo check && instruction.Calls(check) &&
                    (check == rendererVisible || check == penitentVisible ||
                     (check.DeclaringType?.Name == "RendererExtensions" && check.Name == "IsVisibleFrom")))
                    yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Call, resolve);
            }
        }

        private static bool AllowAudioOutsideCamera(bool visible) => visible || _current.Emitter != null;
    }

    [HarmonyPatch]
    private static class RestorePersistentState
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (string typeName in RestoredTypes)
            {
                var type = AccessTools.TypeByName(typeName);
                var method = type != null ? AccessTools.DeclaredMethod(type, "SetCurrentPersistentState") : null;
                if (method != null)
                    yield return method;
            }
        }

        [HarmonyPriority(Priority.First)]
        private static void Prefix(out Context __state) => __state = EnterPersistentRestore();
        private static void Finalizer(Context __state) => Restore(__state);
    }
}
