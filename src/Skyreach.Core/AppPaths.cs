namespace Skyreach.Core;

/// <summary>Per-user folders. Each OS keeps app data in its own conventional place.</summary>
public static class AppPaths
{
    public const string AppFolderName = "Skyreach";

    public static string ConfigDirectory { get; set; } = DefaultConfigDirectory(AppFolderName);

    public static string ConfigFile => Path.Combine(ConfigDirectory, "config.json");
    public static string LogDirectory => Path.Combine(ConfigDirectory, "logs");
    public static string ProactiveTraceDirectory => Path.Combine(LogDirectory, "proactive");
    public static string DownloadedPetsDirectory => Path.Combine(ConfigDirectory, "pets");
    /// <summary>Pictures and long texts that were pasted into a message, so that the agent can open them.</summary>
    public static string PastedDirectory => Path.Combine(ConfigDirectory, "pasted");
    public static string SpeechModelsDirectory => Path.Combine(ConfigDirectory, "models", "stt");
    /// <summary>User-editable hotwords (one phrase per line, optional :score) for local speech recognition.</summary>
    public static string SpeechHotwordsFile => Path.Combine(ConfigDirectory, "stt-hotwords.txt");
    /// <summary>Candidate hit counts for automatic homophone learning before promotion to stt-hotwords.txt.</summary>
    public static string SpeechHotwordCandidatesFile => Path.Combine(ConfigDirectory, "stt-hotword-candidates.json");

    /// <summary>Speech models the Python app downloaded; matching files are copied instead of downloaded again.</summary>
    public static string LegacySpeechModelsDirectory => Path.Combine(DefaultConfigDirectory("Live GPT"), "models", "sherpa-onnx", "stt");

    /// <summary>The Python app's settings, imported once on first start.</summary>
    public static string LegacyConfigFile => Path.Combine(DefaultConfigDirectory("Live GPT"), "config.json");

    /// <summary>Pets shipped beside the executable.</summary>
    public static string BundledPetsDirectory => Path.Combine(AppContext.BaseDirectory, "pets");

    public static string DefaultConfigDirectory(string name)
    {
        if (OperatingSystem.IsWindows())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), name);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsMacOS())
            return Path.Combine(home, "Library", "Application Support", name);
        var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        return Path.Combine(string.IsNullOrEmpty(xdg) ? Path.Combine(home, ".config") : xdg, name.ToLowerInvariant().Replace(' ', '-'));
    }
}
