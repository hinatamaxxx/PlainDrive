using System.Globalization;
using System.Text.Json;

namespace CryptDrive.Localization;

/// <summary>
/// CryptDrive's languages. The Japanese text in the code is the key: <see cref="T"/> gives it in the language in use,
/// from the dictionaries embedded from Localization\{language}.json (<c>{ "日本語": "translation" }</c>). Japanese, and any
/// text a dictionary does not have yet, is shown as written. <see cref="F"/> does the same for a text with places
/// ("{0}") filled in, so a translation can put them in its own order.
/// <para>
/// The language is chosen in "全般" (<see cref="Upload.AppSettings.Language"/>); "" follows Windows' display
/// language. Until <see cref="UseLanguage"/> is called (the tests) the language is Japanese.
/// </para>
/// </summary>
public static class Loc
{
    /// <summary>The language the code is written in (and the keys of the dictionaries).</summary>
    public const string Source = "ja";

    /// <summary>The setting's values, each with its name in its own language ("" is "自動（Windows の設定）", named by the caller).</summary>
    public static IReadOnlyList<(string Code, string Name)> Languages { get; } =
    [
        ("", "Auto"),
        ("ja", "日本語"),
        ("en", "English"),
        ("zh-Hans", "简体中文"),
        ("zh-Hant", "繁體中文"),
        ("ko", "한국어"),
        ("es", "Español"),
        ("pt-BR", "Português (Brasil)"),
        ("fr", "Français"),
        ("de", "Deutsch"),
        ("id", "Bahasa Indonesia"),
        ("th", "ไทย"),
        ("vi", "Tiếng Việt"),
    ];

    private static readonly object Gate = new();
    private static readonly Dictionary<string, IReadOnlyDictionary<string, string>> Loaded = new(StringComparer.Ordinal);
    private static IReadOnlyDictionary<string, string>? _table;

    /// <summary>The language shown: one of <see cref="Languages"/>' codes, never "".</summary>
    public static string EffectiveLanguage { get; private set; } = Source;

    /// <summary>The setting the language was chosen with ("" for Windows' display language).</summary>
    public static string Setting { get; private set; } = "";

    /// <summary>Raised after the language changed (on the thread that changed it): what shows text builds it again.</summary>
    public static event Action? Changed;

    /// <summary><paramref name="ja"/> in the language shown (as written when it is Japanese or not translated yet).</summary>
    public static string T(string ja)
    {
        var table = Volatile.Read(ref _table);
        return table is not null && table.TryGetValue(ja, out var text) && text.Length > 0 ? text : ja;
    }

    /// <summary>
    /// <paramref name="jaTemplate"/> ("{0} をアップロード") in the language shown, with its places filled in. A translation
    /// whose places are broken falls back to the Japanese, so a mistake in a dictionary never stops CryptDrive.
    /// </summary>
    public static string F(string jaTemplate, params object?[] args)
    {
        var template = T(jaTemplate);
        try { return string.Format(CultureInfo.InvariantCulture, template, args); }
        catch (FormatException) when (!ReferenceEquals(template, jaTemplate))
        {
            return string.Format(CultureInfo.InvariantCulture, jaTemplate, args);
        }
    }

    /// <summary>Shows CryptDrive in the language of <paramref name="settingValue"/> ("" or null: Windows' display language).</summary>
    public static void UseLanguage(string? settingValue)
    {
        var setting = settingValue?.Trim() ?? "";
        Apply(setting, Resolve(setting, CultureInfo.CurrentUICulture, CultureInfo.InstalledUICulture));
    }

    /// <summary>
    /// For the tests: shows PlainDrive in <paramref name="language"/>, whatever Windows' language, with the embedded
    /// dictionary or <paramref name="table"/>.
    /// </summary>
    internal static void SetForTesting(string language, IReadOnlyDictionary<string, string>? table = null) =>
        Apply(language, table is not null && !string.IsNullOrEmpty(language) ? language : Resolve(language, CultureInfo.InvariantCulture, CultureInfo.InvariantCulture), table);

    private static void Apply(string setting, string language, IReadOnlyDictionary<string, string>? replacement = null)
    {
        var table = replacement ?? (language == Source ? null : Table(language));
        lock (Gate)
        {
            Setting = setting;
            EffectiveLanguage = language;
            Volatile.Write(ref _table, table);
        }
        Changed?.Invoke();
    }

    /// <summary>
    /// The language for a setting: the setting itself when it is one of <see cref="Languages"/>; otherwise (""
    /// or unknown) Windows' display language, <paramref name="ui"/> (the user's) or else <paramref name="installed"/>.
    /// </summary>
    public static string Resolve(string? setting, CultureInfo ui, CultureInfo installed)
    {
        if (!string.IsNullOrEmpty(setting) && Languages.Any(language => language.Code == setting)) return setting;
        return Detect(ui.Name.Length > 0 ? ui : installed);
    }

    /// <summary>
    /// The language for a culture of Windows: Japanese, Chinese (traditional for Taiwan, Hong Kong and Macao), Korean,
    /// Spanish, Portuguese (Brazil), French, German, Indonesian, Thai, Vietnamese, and English for any other.
    /// </summary>
    public static string Detect(CultureInfo culture)
    {
        var name = culture.Name;
        bool Is(string language) => name.Equals(language, StringComparison.OrdinalIgnoreCase) || name.StartsWith(language + "-", StringComparison.OrdinalIgnoreCase);
        if (Is("ja")) return "ja";
        if (Is("zh"))
        {
            if (Is("zh-Hant") || Is("zh-TW") || Is("zh-HK") || Is("zh-MO") || Is("zh-CHT")) return "zh-Hant";
            return "zh-Hans";
        }
        if (Is("ko")) return "ko";
        if (Is("es")) return "es";
        if (Is("pt")) return "pt-BR";
        if (Is("fr")) return "fr";
        if (Is("de")) return "de";
        if (Is("id") || Is("in")) return "id";
        if (Is("th")) return "th";
        if (Is("vi")) return "vi";
        return "en";
    }

    /// <summary>The dictionary of <paramref name="language"/> (empty when it is not there); read once.</summary>
    public static IReadOnlyDictionary<string, string> Table(string language)
    {
        lock (Gate)
        {
            if (Loaded.TryGetValue(language, out var known)) return known;
            var table = Read(language);
            Loaded[language] = table;
            return table;
        }
    }

    /// <summary>The name of a language's dictionary among the assembly's resources.</summary>
    public static string ResourceName(string language) => $"{typeof(AppBrand).Namespace}.Localization.{language}.json";

    private static IReadOnlyDictionary<string, string> Read(string language)
    {
        try
        {
            using var stream = typeof(Loc).Assembly.GetManifestResourceStream(ResourceName(language));
            if (stream is null) return new Dictionary<string, string>();
            return Parse(stream);
        }
        catch (Exception error) when (error is JsonException or IOException)
        {
            // A broken dictionary: CryptDrive stays in Japanese rather than not starting.
            Console.Error.WriteLine($"Could not read the {language} texts: {error.Message}");
            return new Dictionary<string, string>();
        }
    }

    /// <summary>A dictionary's JSON: an object of Japanese texts and their translations (other values are ignored).</summary>
    public static IReadOnlyDictionary<string, string> Parse(Stream json)
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        var table = new Dictionary<string, string>(StringComparer.Ordinal);
        if (document.RootElement.ValueKind != JsonValueKind.Object) return table;
        foreach (var entry in document.RootElement.EnumerateObject())
            if (entry.Value.ValueKind == JsonValueKind.String && entry.Value.GetString() is { Length: > 0 } text) table[entry.Name] = text;
        return table;
    }
}
