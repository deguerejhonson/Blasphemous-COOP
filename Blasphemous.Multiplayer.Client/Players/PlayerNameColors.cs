using System;
using System.Security.Cryptography;
using System.Text;
using Blasphemous.Multiplayer.Common;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.Players;

internal static class PlayerNameColors
{
    private const string SupremeUnlockKey = "Blasphemous.Multiplayer.SupremePortrait";
    private const string HiddenPortraitDigest = "lsPbs2nWrpRVyc1JWaMF7aip8vTcrJ6OK1kOC8RWOr0=";
    private static string _lastCheckedName;
    private const string PreferenceKey = "Blasphemous.Multiplayer.NameColor";
    private static readonly string[] Labels = { "Yellow", "Red", "Green", "Purple", "Pink", "Black", "White", "Supreme RGB" };
    private static readonly Color32[] Colors =
    {
        new Color32(171, 154, 63, 255),
        new Color32(242, 75, 75, 255),
        new Color32(98, 201, 98, 255),
        new Color32(176, 119, 247, 255),
        new Color32(248, 116, 174, 255),
        new Color32(0, 0, 0, 255),
        new Color32(255, 255, 255, 255),
        new Color32(96, 205, 220, 255),
    };

    internal static int Count => Colors.Length;
    private static byte? assigned;
    private static byte? requested;
    internal static byte Selected => assigned ?? Preferred;
    internal static byte Preferred { get; private set; } =
        (byte)Mathf.Clamp(PlayerPrefs.GetInt(PreferenceKey, 0), 0, Colors.Length - 1);

    internal static Color Get(byte index) => index < Count ? (Color)Colors[index] : Color.gray;
    internal static string GetLabel(byte index) => index < Count ? Labels[index] : "No available color";

    internal static Color Outline(Color color) =>
        color.maxColorComponent < 0.2f ? new Color(0.88f, 0.85f, 0.76f) : Color.black;

    internal static bool SupremeUnlocked { get; private set; } = PlayerPrefs.GetInt(SupremeUnlockKey, 0) != 0;

    internal static void UnlockForName(string playerName)
    {
        if (SupremeUnlocked || string.IsNullOrEmpty(playerName) ||
            string.Equals(_lastCheckedName, playerName, StringComparison.Ordinal))
            return;

        _lastCheckedName = playerName;
        string candidate = SupremeUnlockKey + "|" + playerName.Trim().ToUpperInvariant();
        using var sha256 = SHA256.Create();
        if (!string.Equals(Convert.ToBase64String(sha256.ComputeHash(Encoding.UTF8.GetBytes(candidate))),
            HiddenPortraitDigest, StringComparison.Ordinal))
            return;

        SupremeUnlocked = true;
        PlayerPrefs.SetInt(SupremeUnlockKey, 1);
        PlayerPrefs.Save();
    }

    internal static void Select(byte index)
    {
        if (index >= Count || (index == Protocol.SupremeColorIndex && !SupremeUnlocked))
            return;

        if (Main.Multiplayer.NetworkManager.IsConnected)
        {
            if (requested.HasValue || IsTaken(index))
                return;
            requested = index;
            Main.Multiplayer.NetworkManager.SendNameColor(index);
            return;
        }
        Save(index);
    }

    internal static bool IsTaken(byte index)
    {
        foreach (var player in Main.Multiplayer.OtherPlayerManager.AllConnectedPlayers)
            if (player.NameColor == index)
                return true;
        return false;
    }

    internal static void RequestPreferred() => Main.Multiplayer.NetworkManager.SendNameColor(
        Preferred == Protocol.SupremeColorIndex && !SupremeUnlocked ? (byte)0 : Preferred);

    internal static void ApplyAssigned(byte index)
    {
        assigned = index;
        if (requested == index)
            Save(index);
        requested = null;
        Main.Multiplayer.OtherPlayerManager.RefreshNametagColors();
    }

    internal static void ClearAssignment()
    {
        assigned = null;
        requested = null;
    }

    private static void Save(byte index)
    {
        Preferred = index;
        PlayerPrefs.SetInt(PreferenceKey, index);
        PlayerPrefs.Save();
        Main.Multiplayer.OtherPlayerManager.RefreshNametagColors();
    }
}

