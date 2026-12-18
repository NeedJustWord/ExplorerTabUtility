using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Text.Json;
using System.Reflection;
using System.Globalization;
using System.ComponentModel;
using System.Collections.Generic;
using System.Text.Encodings.Web;

namespace ExplorerTabUtility.Helpers;

/// <summary>
/// Texts of the user interface. Each language is a JSON file named like its culture code, e.g. "de.json":
/// built-in ones in the project folder "Languages", own ones in %APPDATA%\ExplorerTabUtility\Languages.
/// Own files win over built-in ones and may contain only some of the texts. Missing texts are shown in English.
/// XAML: {DynamicResource Preferences.AutoUpdate}, code: Localizer.Get("Preferences.AutoUpdate").
/// </summary>
public sealed class Localizer : INotifyPropertyChanged
{
    public const string Automatic = "auto";
    private const string DefaultLanguage = "en";
    private const string LanguageNameKey = "LanguageName";
    private const string ResourcePrefix = "ExplorerTabUtility.Languages.";
    private const string TemplateFileName = "_template.json"; // Files starting with "_" are not listed

    private static readonly CultureInfo SystemCulture = CultureInfo.CurrentUICulture;
    private static readonly JsonDocumentOptions ReadOptions = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };
    private static readonly Dictionary<string, string> DefaultTexts = LoadBuiltIn(DefaultLanguage);

    // Replaced as a whole, never changed: texts are also read by background threads
    private static volatile Dictionary<string, string> _texts = DefaultTexts;
    private static ResourceDictionary? _resources;

    public static Localizer Instance { get; } = new();
    public static string UserFolder { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Constants.AppName, "Languages");

    /// <summary>Changes with the language. Bind to it to refresh texts that are created by a converter.</summary>
    public int Version { get; private set; }
    public event PropertyChangedEventHandler? PropertyChanged;

    private Localizer() { }

    public static string Get(string key) => Find(key) ?? key;
    public static string? Find(string key) => _texts.TryGetValue(key, out var text) ? text : null;

    public static string Format(string key, params object[] args)
    {
        try
        {
            return string.Format(Get(key), args);
        }
        catch (FormatException)
        {
            // Wrong placeholder in an own translation
            return string.Format(DefaultTexts[key], args);
        }
    }

    /// <summary>Built-in and own languages with their display names, sorted by name.</summary>
    public static IReadOnlyList<(string Code, string Name)> GetLanguages()
    {
        return GetBuiltInCodes().Concat(GetUserFiles().Select(Path.GetFileNameWithoutExtension))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(code => (code!, GetLanguageName(code!)))
            .OrderBy(language => language.Item2, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    /// <summary>Switches the language immediately, must be called on the UI thread.</summary>
    /// <param name="language">Culture code or <see cref="Automatic"/> for the language of Windows</param>
    /// <returns>Error message if an own language file is invalid, otherwise null</returns>
    public static string? Apply(string language)
    {
        string? error = null;
        var code = language == Automatic ? FindSystemLanguage() : language;
        var texts = new Dictionary<string, string>(DefaultTexts);

        // "de-AT" is based on "de"
        foreach (var part in GetParentCodes(code).Reverse())
        {
            Merge(LoadBuiltIn(part));
            var userFile = GetUserFiles().FirstOrDefault(file => IsSameCode(Path.GetFileNameWithoutExtension(file), part));
            if (userFile == null) continue;

            try
            {
                Merge(Parse(File.ReadAllText(userFile)));
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                error = Format("Message.LanguageFileInvalid", Path.GetFileName(userFile), ex.Message);
            }
        }

        _texts = texts;
        UpdateCulture(code);
        UpdateResources(texts);

        Instance.Version++;
        Instance.PropertyChanged?.Invoke(Instance, new PropertyChangedEventArgs(nameof(Version)));
        return error;

        void Merge(Dictionary<string, string> source)
        {
            foreach (var text in source) texts[text.Key] = text.Value;
        }
    }

    /// <summary>Writes all English texts to a file in <see cref="UserFolder"/> as a starting point for a translation.</summary>
    public static string CreateTemplate()
    {
        Directory.CreateDirectory(UserFolder);
        var path = Path.Combine(UserFolder, TemplateFileName);
        File.WriteAllText(path, JsonSerializer.Serialize(DefaultTexts, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }));
        return path;
    }

    private static string FindSystemLanguage()
    {
        var available = GetLanguages();
        return GetParentCodes(SystemCulture.Name)
            .FirstOrDefault(code => available.Any(language => IsSameCode(language.Code, code))) ?? DefaultLanguage;
    }

    /// <summary>"de-AT" → "de-AT", "de"</summary>
    private static IEnumerable<string> GetParentCodes(string code)
    {
        while (code.Length > 0)
        {
            yield return code;
            code = code.Substring(0, Math.Max(code.LastIndexOf('-'), 0));
        }
    }

    private static string GetLanguageName(string code)
    {
        // Own file first, it may be broken
        var userFile = GetUserFiles().FirstOrDefault(file => IsSameCode(Path.GetFileNameWithoutExtension(file), code));
        try
        {
            if (userFile != null && Parse(File.ReadAllText(userFile)).TryGetValue(LanguageNameKey, out var name) && !IsTemplateName(name))
                return name;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // The error is shown when the language is selected
        }

        if (LoadBuiltIn(code).TryGetValue(LanguageNameKey, out var builtInName)) return builtInName;

        try
        {
            return CultureInfo.GetCultureInfo(code).NativeName;
        }
        catch (CultureNotFoundException)
        {
            return code;
        }

        // The name was not translated yet
        bool IsTemplateName(string name) => name == DefaultTexts[LanguageNameKey] && !IsSameCode(code, DefaultLanguage);
    }

    private static bool IsSameCode(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string[] GetUserFiles()
    {
        try
        {
            if (!Directory.Exists(UserFolder)) return [];
            return Directory.GetFiles(UserFolder, "*.json").Where(file => !Path.GetFileName(file).StartsWith("_")).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static IEnumerable<string> GetBuiltInCodes() => Assembly.GetExecutingAssembly().GetManifestResourceNames()
        .Where(name => name.StartsWith(ResourcePrefix))
        .Select(name => name.Substring(ResourcePrefix.Length, name.Length - ResourcePrefix.Length - ".json".Length));

    private static Dictionary<string, string> LoadBuiltIn(string code)
    {
        var name = GetBuiltInCodes().FirstOrDefault(builtIn => IsSameCode(builtIn, code));
        if (name == null) return new Dictionary<string, string>();

        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"{ResourcePrefix}{name}.json")!;
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    }

    private static Dictionary<string, string> Parse(string json)
    {
        using var document = JsonDocument.Parse(json, ReadOptions);
        if (document.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException("{ } expected");

        var texts = new Dictionary<string, string>();
        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() is { Length: > 0 } text)
                texts[property.Name] = text;
        }
        return texts;
    }

    // For the texts of libraries, e.g. the update window
    private static void UpdateCulture(string code)
    {
        try
        {
            var culture = CultureInfo.GetCultureInfo(code);
            CultureInfo.CurrentUICulture = culture;
            CultureInfo.DefaultThreadCurrentUICulture = culture;
        }
        catch (CultureNotFoundException)
        {
            // Own file with any other name
        }
    }

    private static void UpdateResources(Dictionary<string, string> texts)
    {
        var resources = new ResourceDictionary();
        foreach (var text in texts) resources[text.Key] = text.Value;

        var dictionaries = Application.Current.Resources.MergedDictionaries;
        dictionaries.Add(resources);
        if (_resources != null) dictionaries.Remove(_resources);
        DetachedElements.Replace(_resources, resources);
        _resources = resources;
    }
}
