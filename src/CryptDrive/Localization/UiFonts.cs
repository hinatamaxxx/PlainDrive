using System.Windows;
using System.Windows.Markup;
using System.Windows.Media;

namespace CryptDrive.Localization;

/// <summary>
/// The language tag (xml:lang) and the font CryptDrive's windows are drawn with, for the language shown
/// (<see cref="Loc.EffectiveLanguage"/>): Windows' own UI font of that language, as a Windows installed in it shows its
/// apps. Without them WPF used this PC's message font and language whatever was chosen: on a Japanese Windows, English,
/// German, Korean and Chinese pages drew "\" in paths as "¥" and Chinese in Japanese letterforms.
/// </summary>
public static class UiFonts
{
    /// <summary>The language tag of a language code (12 supported languages).</summary>
    public static string Tag(string language) => language switch
    {
        "en" => "en-US",
        "zh-Hans" => "zh-CN",
        "zh-Hant" => "zh-TW",
        "ko" => "ko-KR",
        "es" => "es-ES",
        "pt-BR" => "pt-BR",
        "fr" => "fr-FR",
        "de" => "de-DE",
        "id" => "id-ID",
        "th" => "th-TH",
        "vi" => "vi-VN",
        _ => "ja-JP"
    };

    /// <summary>The font of a language: Windows 11's UI font for it, then Segoe UI for what it lacks.</summary>
    public static string FontNames(string language) => language switch
    {
        "en" or "de" or "es" or "pt-BR" or "fr" or "id" or "vi" => "Segoe UI Variable Text, Segoe UI",
        "ko" => "Malgun Gothic, Segoe UI Variable Text, Segoe UI",
        "zh-Hans" => "Microsoft YaHei UI, Segoe UI Variable Text, Segoe UI",
        "zh-Hant" => "Microsoft JhengHei UI, Segoe UI Variable Text, Segoe UI",
        "th" => "Leelawadee UI, Segoe UI Variable Text, Segoe UI",
        _ => "Yu Gothic UI, Segoe UI Variable Text, Segoe UI"
    };

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Window, object> Following = new();

    private static readonly Dictionary<string, FontFamily> Families = new(StringComparer.Ordinal);

    /// <summary>The font of the language shown.</summary>
    public static FontFamily Font
    {
        get
        {
            var names = FontNames(Loc.EffectiveLanguage);
            lock (Families)
            {
                if (!Families.TryGetValue(names, out var family)) Families[names] = family = new FontFamily(names);
                return family;
            }
        }
    }

    /// <summary>The language tag of the language shown.</summary>
    public static XmlLanguage Language => XmlLanguage.GetLanguage(Tag(Loc.EffectiveLanguage));

    /// <summary>Draws <paramref name="element"/> (and what it holds) in the language shown and its font.</summary>
    public static void Apply(FrameworkElement element)
    {
        element.Language = Language;
        element.SetValue(System.Windows.Documents.TextElement.FontFamilyProperty, Font);
    }

    /// <summary>
    /// A window in the language shown and its font, following another language chosen while it is open (the window
    /// builds its words again by itself).
    /// </summary>
    public static void Follow(Window window)
    {
        Apply(window);
        // (once a window, however often its frame is set up)
        lock (Following) { if (Following.TryGetValue(window, out _)) return; Following.Add(window, new object()); }
        Action changed = () => window.Dispatcher.BeginInvoke(() => Apply(window));
        Loc.Changed += changed;
        window.Closed += (_, _) => Loc.Changed -= changed;
    }
}
