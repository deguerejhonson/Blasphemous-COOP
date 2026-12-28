using System;
using System.Globalization;

namespace Blasphemous.Multiplayer.Common;

public static class Protocol
{
    // Maybe use this instead of two separate ones
    public const int VERSION = 0;
    public const byte NetworkVersion = 12;
    public const byte BossRoomAuthorityActor = byte.MaxValue;
    public const byte BossAmanecidaShieldActor = 2;
    public const byte BossCrisantaEndingActor = 3;
    public const byte BossOldmanSummonActor = 4;
    public const string NativeBossAttackEffectPrefix = "coop/boss-native-fx/";
    public const int MaxWorldBaselineBytes = 4 * 1024 * 1024;
    public const int WorldBaselineChunkBytes = 24 * 1024;
    public const int WorldBaselineChunkHeader = 2 * sizeof(int);

    public static bool TryReadWorldBaselineChunk(byte[] packet, int header, out int total, out int offset)
    {
        total = offset = 0;
        int count = packet.Length - header - WorldBaselineChunkHeader;
        if (header < 0 || count <= 0 || count > WorldBaselineChunkBytes)
            return false;
        total = BitConverter.ToInt32(packet, header);
        offset = BitConverter.ToInt32(packet, header + sizeof(int));
        return total > 0 && total <= MaxWorldBaselineBytes && offset >= 0 && count <= total - offset;
    }
    public const byte InitialProgressBit = 0x80;
    public const byte SupremeColorIndex = 7;
    public const byte PlayerColorCount = SupremeColorIndex + 1;
    public const string CommonEnemyAudioPrefix = "coop/enemy/";
    public const string RoomEnemyAudioPrefix = "coop/enemy-audio/";
    public const string EnemyAudioRefresh = "audio-update";
    public const string WorldAudioEventIdPrefix = "w-";
    public const int EnemyAudioLoopTimeoutMs = 1000;
    public const string SpectatorScenePrefix = "spectate/";
    public const string CommonEnemyDamagePrefix = "common-enemy:";
    public const string ExpositoRoom = "D05Z02S14";
    public const string ExpositoBossRushRoom = "D22Z01S07";
    public static bool IsExpositoRoom(string scene) => scene == ExpositoRoom || scene == ExpositoBossRushRoom;
    public const string ExpositoGrabPrefix = "coop/exposito-grab/";
    public const string ExpositoPoseMessage = "wurm-pose";
    public const int ExpositoPosePartsPerMessage = 12;
    public const int ExpositoPoseMaxParts = 192;
    public const string BurntFaceRoom = "D02Z03S20";
    public const string BurntFaceBossRushRoom = "D22Z01S03";
    public static bool IsBurntFaceRoom(string scene) => scene == BurntFaceRoom || scene == BurntFaceBossRushRoom;
    public const string BurntFacePoseMessage = "burnt-face-pose";
    public const string BurntFaceActionMessage = "burnt-face-action";
    public const string ProjectileAppearanceMessage = "shot-appearance";
    public const string ProjectileVisualMessage = "shot-visual";
    public const string ThreeAnguishesRoom = "D03BZ01S01";
    public const string ThreeAnguishesBossRushRoom = "D22Z01S04";
    public static bool IsThreeAnguishesRoom(string scene) => scene == ThreeAnguishesRoom || scene == ThreeAnguishesBossRushRoom;
    public const string ThreeAnguishesPoseMessage = "anguishes-pose";
    public const string ThreeAnguishesSummonMessage = "anguishes-summon";
    public const string ThreeAnguishesTrapMessage = "anguishes-traps";
    public const string ThreeAnguishesAttackMessage = "anguishes-attack";

    public static bool IsThreeAnguishesAttackVisual(string[] fields, int start)
    {
        int count = fields.Length - start;
        if (count < 2)
            return false;
        return fields[start + 1] switch
        {
            "area" => count == 9,
            "line" or "piece" => count == 8,
            _ => false
        };
    }
    public const string ThreeAnguishesMinionPrefix = "anguish-minion-";
    public const string TenPiedadRoom = "D01Z04S18";
    public const string TenPiedadBossRushRoom = "D22Z01S02";
    public static bool IsTenPiedadRoom(string scene) => scene == TenPiedadRoom || scene == TenPiedadBossRushRoom;
    public const string TenPiedadBossId = "BS01";
    public const string MelquiadesRoom = "D04Z02S22";
    public const string MelquiadesBossRushRoom = "D22Z01S06";
    public const string MelquiadesEffectPrefix = "coop/melquiades/";
    public const string SierpesEffectPrefix = "coop/sierpes/";
    public const string PontiffEffectPrefix = "coop/pontiff/";
    public const string PontiffOldmanRoom = "D07Z01S02";
    public const string PontiffGiantRoom = "D07Z01S05";
    public const string PontiffOldmanRushRoom = "D22Z01S10";
    public const string PontiffGiantRushRoom = "D22Z01S11";
    public const string PontiffSentinelRoom = "D24Z01S01";

    public static bool IsPontiffRoom(string room) => room is PontiffOldmanRoom or PontiffGiantRoom or
        PontiffOldmanRushRoom or PontiffGiantRushRoom or PontiffSentinelRoom;
    public const string SierpesRoom = "D20Z02S08";
    public const string SierpesBossRushRoom = "D22Z01S17";

    public static bool TryReadProjectileVisual(string payload, out byte[] state)
    {
        state = null;
        if (payload.Length < 4 || payload.Length > 132)
            return false;
        try
        {
            var data = Convert.FromBase64String(payload.Replace('_', '/'));
            if (data.Length < 2 || data.Length > 98 || data[0] + data[1] != data.Length - 2)
                return false;
            for (int i = 2; i < data.Length; i++)
                if (data[i] > (i < data[0] + 2 ? 1 : 3))
                    return false;
            state = data;
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static bool TryReadProjectileContact(string[] fields, int offset, out int sample, out float x, out float y)
    {
        sample = 0;
        x = y = 0f;
        return fields.Length == offset + 4 &&
            int.TryParse(fields[offset], NumberStyles.None, CultureInfo.InvariantCulture, out int id) && id > 0 &&
            int.TryParse(fields[offset + 1], NumberStyles.None, CultureInfo.InvariantCulture, out sample) &&
            sample > 0 && sample < int.MaxValue &&
            float.TryParse(fields[offset + 2], NumberStyles.Float, CultureInfo.InvariantCulture, out x) &&
            float.TryParse(fields[offset + 3], NumberStyles.Float, CultureInfo.InvariantCulture, out y) &&
            !float.IsNaN(x) && !float.IsInfinity(x) && !float.IsNaN(y) && !float.IsInfinity(y);
    }

    public static bool TryReadEnemyDamageId(string id, out int roomVersion, out string enemy)
    {
        roomVersion = 0;
        enemy = string.Empty;
        if (!id.StartsWith(CommonEnemyDamagePrefix, StringComparison.Ordinal))
            return false;
        int start = CommonEnemyDamagePrefix.Length;
        int separator = id.IndexOf(':', start);
        if (separator <= start || separator == id.Length - 1 ||
            !int.TryParse(id.Substring(start, separator - start), out roomVersion) || roomVersion <= 0)
            return false;
        enemy = id.Substring(separator + 1);
        return true;
    }

    public const string WardenScene = "D17Z01S11";
    public const string WardenBossId = "BS13";
    public const string WardenDefeatedFlag = "D17Z01_BOSSDEAD";
    /// <summary>
    /// The default ip used by client and server
    /// </summary>
    public const string DEFAULT_IP = "localhost";

    /// <summary>
    /// The default port used by client and server
    /// </summary>
    public const int DEFAULT_PORT = 27051;
}
