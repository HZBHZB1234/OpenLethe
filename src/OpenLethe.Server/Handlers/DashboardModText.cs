using OpenLethe.Server.Extraction;

namespace OpenLethe.Server.Handlers;

/// <summary>
/// The wording a mod gives its custom identity.
///
/// A custom identity only exists as {id, characterId}: the id is invented by the mod author, so no
/// localisation table the game ships can name it and the panel used to print it as a bare number.
/// The mod ships the text itself, in custom_limbus_locale/&lt;Lang&gt;/personalityList (see
/// <see cref="ModContent"/> for the layout), usually in English and Simplified Chinese.
///
/// Picking the language: the exact match first, then the two languages mods actually ship, then
/// anything. A translation pack counts as Chinese here - every pack the client loads is a Chinese
/// one, and a mod's own "zh-CN" is the text that pack's users expect.
/// </summary>
public static class DashboardModText
{
    /// The card title in the best available language: the mod's title, else its name, else "".
    public static string Title(ModPersonality? entry, DashboardText.Source source)
    {
        if (entry is null) return "";

        var text = Pick(entry, Preference(source));
        var title = DashboardText.StripMarkup(text?.Title);
        return title.Length > 0 ? title : DashboardText.StripMarkup(text?.Name);
    }

    /// The languages to look for, best first. Head is what the selected text language maps to; the
    /// tail is what mods ship when they ship only one.
    internal static IReadOnlyList<string> Preference(DashboardText.Source source)
    {
        var head =
            source.Id.Equals("en", StringComparison.OrdinalIgnoreCase) ? "EN" :
            source.Id.Equals("jp", StringComparison.OrdinalIgnoreCase) ? "JP" :
            source.Id.Equals("kr", StringComparison.OrdinalIgnoreCase) ? "KR" :
            // A pack under the game's lang directory is a community translation - Chinese in practice.
            source.Kind.Equals("lang", StringComparison.OrdinalIgnoreCase) ? "zh-CN" :
            source.Id;

        return [head, "EN", "zh-CN"];
    }

    private static ModText? Pick(ModPersonality entry, IReadOnlyList<string> preference)
    {
        foreach (var wanted in preference)
        {
            foreach (var (lang, text) in entry.Locales)
            {
                if (lang.Equals(wanted, StringComparison.OrdinalIgnoreCase)) return text;
            }
        }

        // A mod that ships a language nobody asked for is still better than a bare id.
        return entry.Locales.Count > 0 ? entry.Locales[0].Value : null;
    }
}
