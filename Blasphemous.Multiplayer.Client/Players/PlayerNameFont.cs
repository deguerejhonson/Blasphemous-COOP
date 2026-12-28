using UnityEngine;
using UnityEngine.UI;

namespace Blasphemous.Multiplayer.Client.Players;

internal static class PlayerNameFont
{
    private static Font fallback;

    internal static Font Fallback => fallback != null ? fallback :
        fallback = Resources.GetBuiltinResource<Font>("Arial.ttf");

    internal static Font ForText(Text template, string text)
    {
        Font font = template != null ? template.font : null;
        if (font == null)
            return Fallback;

        foreach (char character in text)
            if (character > 127 && !char.IsWhiteSpace(character) && !font.HasCharacter(character))
                return Fallback;

        return font;
    }
}
