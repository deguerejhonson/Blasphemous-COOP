using System;
using System.Collections.Generic;
using System.Linq;
using Gameplay.UI.Widgets;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace Blasphemous.Multiplayer.Client;

[HarmonyPatch]
internal static class CoopConsoleInput
{
    private static readonly System.Reflection.MethodInfo RunInternal =
        AccessTools.DeclaredMethod(typeof(ConsoleWidget), "ProcessInternalCommand");
    private static string[] _choices;
    private static int _selected;

#if COOP_DEBUG_TOOLS
    internal static void ToggleDebugShortcut()
    {
        if (!Application.isFocused || !Input.GetKeyDown(KeyCode.F12) ||
            ConsoleWidget.Instance?.IsEnabled() == true)
            return;

        bool enable = !(DebugPenitentHitKill.GodMode && DebugPenitentHitKill.Enabled && DebugMapTeleport.Enabled);
        DebugPenitentHitKill.GodMode = enable;
        DebugPenitentHitKill.UpdateGodMode();
        DebugPenitentHitKill.Enabled = enable;
        DebugMapTeleport.SetEnabled(enable);
        Main.Multiplayer.NotificationManager.DisplayNotification(enable
            ? "God mode, one-hit kills and teleport enabled."
            : "God mode, one-hit kills and teleport disabled.");
    }
#endif

    [HarmonyPrefix]
    [HarmonyPatch(typeof(ConsoleWidget), "CheckConsoleKeys")]
    private static bool SelectCommand(ConsoleWidget __instance, InputField ___input)
    {
        if (___input == null || !__instance.IsEnabled())
            return true;

        if (___input.text == "/")
        {
            _choices = __instance.GetAllNames().Concat(new MultiplayerCommand().CommandPaths())
                .Where(name => !string.IsNullOrEmpty(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
            for (int i = 0; i < _choices.Length; i += 4)
                __instance.Write(string.Join("  |  ", _choices.Skip(i).Take(4).ToArray()));
            __instance.Write("Use ↑ e ↓ para escolher. Enter preenche a caixa. Pressione Enter de novo para enviar.");
            _selected = 0;
            ___input.text = string.Empty;
            return false;
        }

        if (_choices == null || _choices.Length == 0 || ___input.text.Length != 0)
        {
            _choices = null;
            return true;
        }

        if (Input.GetKeyDown(KeyCode.Return))
        {
            ___input.text = _choices[_selected];
            ___input.MoveTextEnd(false);
            _choices = null;
            return false;
        }

        int step = Input.GetKeyUp(KeyCode.DownArrow) ? 1 :
            Input.GetKeyUp(KeyCode.UpArrow) ? -1 : 0;
        if (step == 0)
            return true;

        _selected = (_selected + step + _choices.Length) % _choices.Length;
        __instance.Write("> " + _choices[_selected]);
        return false;
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(ConsoleWidget), nameof(ConsoleWidget.SetEnabled))]
    private static void ResetSelection(bool __0)
    {
        if (!__0)
            _choices = null;
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(ConsoleWidget), nameof(ConsoleWidget.ProcessCommand))]
    private static bool RunCommandBatch(ConsoleWidget __instance, string __0)
    {
        _choices = null;
        if (string.IsNullOrEmpty(__0) || __0.IndexOfAny(new[] { ';', '\n', '\r' }) < 0)
            return true;

        bool quoted = false;
        var lines = new List<string>();
        int start = 0;
        for (int i = 0; i < __0.Length; i++)
        {
            char current = __0[i];
            if (current == '"' && (i == 0 || __0[i - 1] != '\\'))
                quoted = !quoted;
            if (quoted || (current != ';' && current != '\n' && current != '\r'))
                continue;

            lines.Add(__0.Substring(start, i - start).Trim());
            start = i + 1;
        }
        if (start == 0)
            return true;

        lines.Add(__0.Substring(start).Trim());
        foreach (string line in lines)
            if (line.Length > 0 && RunInternal?.Invoke(__instance, new object[] { line }) is not true)
                __instance.ProcessCommand(line);
        return false;
    }
}
