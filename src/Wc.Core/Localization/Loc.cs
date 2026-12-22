using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace Wc.Core.Localization;

/// <summary>Language of the user-visible text. Russian stays the source language: every
/// literal in the code is Russian, and the English table maps it to English.</summary>
public enum UiLanguage
{
    Russian,
    English,
}

/// <summary>Runtime language switch. The elevated agent reads the same setting, so results
/// that come back from it are already in the selected language.</summary>
public static class Loc
{
    public static UiLanguage Language { get; private set; } = UiLanguage.Russian;

    /// <summary>Texts that were asked for in English but have no translation yet.</summary>
    public static List<string> Missing { get; } = [];

    public static void SetLanguage(UiLanguage language) => Language = language;

    public static UiLanguage Parse(string? code) =>
        code?.Trim().ToLowerInvariant() switch
        {
            "en" or "eng" or "english" => UiLanguage.English,
            _ => UiLanguage.Russian,
        };

    public static string Code(UiLanguage language) => language == UiLanguage.English ? "en" : "ru";

    /// <summary>Human name of the language, always written in that language.</summary>
    public static string Name(UiLanguage language) => language == UiLanguage.English ? "English" : "Русский";

    /// <summary>Russian template → English text; Russian itself returns the template. Pure: no
    /// state is read and nothing is recorded, so a fragment can be rendered in a fixed language.</summary>
    public static string TranslateFor(UiLanguage language, string template) =>
        language == UiLanguage.English && EnStrings.Map.TryGetValue(template ?? string.Empty, out var english)
            ? english
            : template ?? string.Empty;

    /// <summary>Russian template → text in the current language; unknown English templates are
    /// recorded in <see cref="Missing"/> so a forgotten line is visible in diagnostics.</summary>
    internal static string Translate(string template)
    {
        if (Language != UiLanguage.English) return template ?? string.Empty;
        if (EnStrings.Map.TryGetValue(template ?? string.Empty, out var english)) return english;
        lock (Missing)
        {
            if (!Missing.Contains(template!)) Missing.Add(template!);
        }
        return template ?? string.Empty;
    }

    /// <summary>Formatting culture of a language: numbers and dates follow the text, not the OS
    /// setting, so an English window never shows "106,4 GB".</summary>
    public static CultureInfo CultureFor(UiLanguage language) =>
        CultureInfo.GetCultureInfo(language == UiLanguage.English ? "en-US" : "ru-RU");

    /// <summary>Formatting culture of the current language.</summary>
    public static CultureInfo Culture => CultureFor(Language);

    /// <summary>Plain text.</summary>
    public static string Tr(string text) => Translate(text ?? string.Empty);

    /// <summary>Interpolated text: the template keeps <c>{0}</c>, <c>{1}</c>… placeholders and is
    /// translated before the values are substituted, so English word order is free.</summary>
    public static string Tr(LocalizedText text) => text.Render();
}

/// <summary>Interpolated string handler that captures the template and the values separately,
/// so <c>Tr($"освобождено {mb} МБ")</c> can be translated as <c>freed {0} MB</c>.</summary>
[InterpolatedStringHandler]
public struct LocalizedText
{
    private readonly StringBuilder _template;
    private readonly List<object?> _values;

    public LocalizedText(int literalLength, int formattedCount)
    {
        _template = new StringBuilder(literalLength + formattedCount * 3);
        _values = new List<object?>(formattedCount);
    }

    public void AppendLiteral(string value) => _template.Append(value);

    public void AppendFormatted<T>(T value)
    {
        _template.Append('{').Append(_values.Count).Append('}');
        _values.Add(value);
    }

    public void AppendFormatted<T>(T value, string? format)
    {
        _template.Append('{').Append(_values.Count);
        if (!string.IsNullOrEmpty(format)) _template.Append(':').Append(format);
        _template.Append('}');
        _values.Add(value);
    }

    public void AppendFormatted<T>(T value, int alignment)
    {
        _template.Append('{').Append(_values.Count).Append(',').Append(alignment).Append('}');
        _values.Add(value);
    }

    public void AppendFormatted<T>(T value, int alignment, string? format)
    {
        _template.Append('{').Append(_values.Count).Append(',').Append(alignment);
        if (!string.IsNullOrEmpty(format)) _template.Append(':').Append(format);
        _template.Append('}');
        _values.Add(value);
    }

    public void AppendFormatted(string? value) => AppendFormatted<string?>(value);

    public void AppendFormatted(object? value) => AppendFormatted<object?>(value);

    public readonly string Template => _template.ToString();

    public readonly string Render() => RenderIn(Loc.Language);

    /// <summary>Renders in a fixed language (tests, and any fragment that must not follow the UI).</summary>
    public readonly string RenderIn(UiLanguage language)
    {
        var template = _template.ToString();
        var translated = Loc.TranslateFor(language, template);
        var culture = Loc.CultureFor(language);
        if (_values.Count == 0) return translated;
        try
        {
            return string.Format(culture, translated, _values.ToArray());
        }
        catch (FormatException)
        {
            // a translation with a broken placeholder must never crash the UI
            return string.Format(culture, template, _values.ToArray());
        }
    }

    public override readonly string ToString() => Render();
}
