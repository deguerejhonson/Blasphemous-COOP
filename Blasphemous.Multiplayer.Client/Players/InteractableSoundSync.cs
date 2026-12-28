using Blasphemous.Multiplayer.Client.Audio;
using Framework.Managers;
using System;
using System.Collections;
using System.Globalization;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.Players
{
    internal static class InteractableSoundSync
    {
        internal const string EventPrefix = "coop/interactable/sound/";

        internal static void Send(string key, float delay, Vector3 point, bool catalog)
        {
            var multiplayer = Main.Multiplayer;
            if (multiplayer?.NetworkManager.IsConnected != true || string.IsNullOrEmpty(key))
                return;

            string data = string.Format(CultureInfo.InvariantCulture, "{0}/{1:R}/{2:R}/{3:R}/{4:R}/{5}",
                catalog ? "catalog" : "event", delay, point.x, point.y, point.z, key);
            multiplayer.PlayerAudioSyncManager.Send(EventPrefix + data);
        }

        internal static void Receive(string message)
        {
            string[] parts = message.Substring(EventPrefix.Length).Split(new[] { '/' }, 6);
            if (parts.Length != 6 || (parts[0] != "catalog" && parts[0] != "event") ||
                !TryNumber(parts[1], out float delay) || delay < 0f || delay > 10f ||
                !TryNumber(parts[2], out float x) || !TryNumber(parts[3], out float y) ||
                !TryNumber(parts[4], out float z) || string.IsNullOrEmpty(parts[5]))
                return;

            Vector3 position = new Vector3(x, y, z);
            if (delay > 0f)
                Main.Instance.StartCoroutine(PlayDelayed(parts[5], position, parts[0] == "catalog", delay));
            else
                Play(parts[5], position, parts[0] == "catalog");
        }

        private static IEnumerator PlayDelayed(string key, Vector3 position, bool catalog, float delay)
        {
            var level = Core.LevelManager?.currentLevel;
            yield return new WaitForSeconds(delay);
            if (level != null && ReferenceEquals(level, Core.LevelManager?.currentLevel) &&
                Main.Multiplayer.NetworkManager.IsConnected)
                Play(key, position, catalog);
        }

        internal static void Play(string key, Vector3 position, bool catalog)
        {
            if (string.IsNullOrEmpty(key) || Core.Audio == null)
                return;

            var audio = Core.Audio;
            var sound = catalog ? audio.CreateCatalogEvent(key, position) : audio.CreateEvent(key, position);
            PlayerAudioSyncManager.PlaySpatialOneShot(sound, position);
        }

        internal static bool TryNumber(string text, out float value) =>
            float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
            !float.IsNaN(value) && !float.IsInfinity(value);
    }
}

