using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Configuration;

/// <summary>
/// User settings. Keys match the Python app's config.json so its settings import unchanged.
/// </summary>
public sealed class AppSettings
{
    public int Version { get; set; } = 1;
    /// <summary>"" follows the system, otherwise "en" or "zh".</summary>
    public string Language { get; set; } = "";

    /// <summary>Hold to talk, release to send. Stored under its old name, so a key the user chose stays.</summary>
    [JsonPropertyName("hotkey_hold_without_screenshot")]
    public string HotkeyTalk
    {
        get => _hotkeyTalk ?? (Is(_hotkeyFreeMic, "Right Alt", "Alt") ? "Right Ctrl" : "Right Alt");
        set => _hotkeyTalk = value ?? "";
    }
    /// <summary>The user's last choice. Free mic starts with it.</summary>
    public bool FreeMic { get; set; } = true;
    /// <summary>Turns free mic on and off.</summary>
    public string HotkeyFreeMic
    {
        get => _hotkeyFreeMic ?? (Is(_hotkeyTalk, "Right Ctrl", "Ctrl") ? "ScrollLock" : "Right Ctrl");
        set => _hotkeyFreeMic = value ?? "";
    }
    // Null when the file does not name a key, until Normalize. Older files name only one, and the default of the other must not collide with it.
    private string? _hotkeyTalk, _hotkeyFreeMic;
    private static bool Is(string? key, params string[] names) => names.Contains(key?.Trim(), StringComparer.OrdinalIgnoreCase);
    /// <summary>Forget the chosen keys and use the defaults again.</summary>
    public void ResetHotkeys() => _hotkeyTalk = _hotkeyFreeMic = null;
    /// <summary>Free mic may listen while sound plays, even when Windows cannot remove the echo.</summary>
    public bool FreeMicHeadphones { get; set; }
    /// <summary>Free mic ignores quieter sound, in dB. The lowest value hears everything.</summary>
    public int FreeMicMinLevel { get; set; } = Voice.LevelGate.Default;

    public bool AutoHide { get; set; }
    /// <summary>While the user speaks, keep pictures of the screen that Codex can look at. Nothing is attached to messages.</summary>
    public bool AutoScreenshots { get; set; } = true;
    public bool CaptureCursor { get; set; } = true;

    /// <summary>Skyreach's own guide for the main chat comes before the user's AGENTS.md. It follows the interface language.</summary>
    public bool BuiltInGuide { get; set; } = true;
    /// <summary>Keep and use notes about the user in AGENTS.md. Stored under its old name, so the user's choice stays.</summary>
    public bool LearnPreferences { get; set; } = true;
    /// <summary>Skyreach's chats may see and operate every window, without asking.</summary>
    public bool PcControl { get; set; } = true;
    /// <summary>Skyreach's chats may read other Codex, Claude Code and Antigravity chats and send them tasks.</summary>
    public bool AgentTasks { get; set; } = true;
    public bool PreferQuota { get; set; } = true;
    /// <summary>Whether tasks in other chats pause for confirmation or a countdown before launching: "smart", "immediate" or "always".</summary>
    public string TaskConfirmation { get; set; } = Chat.TaskConfirmation.Smart;
    /// <summary>How long a medium task counts down before it is sent.</summary>
    public int TaskCountdownSeconds { get; set; } = Chat.TaskConfirmation.DefaultCountdown;
    /// <summary>
    /// The one model and thinking level of each agent, for Skyreach's own chat and for tasks. "" leaves them to the agent. A model is "tier:flagship",
    /// "tier:balanced" or "tier:economy", which follow new versions, or the ID of one that stays. Null when the user never chose. Then a new main chat
    /// goes on with the model of the chat before it.
    /// </summary>
    public string? CodexModel { get; set; }
    public string CodexEffort { get; set; } = "";
    public string? ClaudeModel { get; set; }
    public string ClaudeEffort { get; set; } = "";
    public string? AntigravityModel { get; set; }
    public string AntigravityEffort { get; set; } = "";
    /// <summary>The size, in tokens, from which Skyreach shortens its own chat in a pause, with every agent. See <see cref="Chat.ChatLength"/>.</summary>
    public int CompactChatAt { get; set; } = Chat.ChatLength.Default;
    /// <summary>The agent, model and thinking level for the side chats, in which Skyreach's own chat looks something up.</summary>
    public string SideChatApp { get; set; } = Chat.AgentTasks.Codex;
    public string SideChatModel { get; set; } = Chat.AgentTasks.DefaultSideModel.Model;
    public string SideChatEffort { get; set; } = "";
    /// <summary>The prompt and preferences of an older version, until <see cref="Guide.UserGuide"/> has them in AGENTS.md.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, JsonElement>? Unmigrated { get; set; }

    public string DefaultProvider { get; set; } = Chat.CodexAppServerBackend.Id;
    /// <summary>The Codex chat (thread ID) open when Skyreach last closed; reopened at launch.</summary>
    public string CodexChat { get; set; } = "";
    /// <summary>
    /// The Codex account of the main chat: "" for the default one, which Codex itself uses, or the ID of another one in
    /// <see cref="Chat.CodexAccounts"/>. Each account has its own chats, so the open chat of another one is in <see cref="CodexAccountChats"/>.
    /// </summary>
    public string CodexAccount { get; set; } = "";
    public Dictionary<string, string> CodexAccountChats { get; set; } = new();
    public Dictionary<string, Chat.ModelChoice> CodexAccountModels { get; set; } = new();
    /// <summary>The same for Claude Code (session ID).</summary>
    public string ClaudeChat { get; set; } = "";
    /// <summary>The same for Antigravity (conversation ID).</summary>
    public string AntigravityChat { get; set; } = "";

    /// <summary>The user went through the setup wizard and agreed to what Skyreach may do. Until then it opens at every start.</summary>
    public bool SetupCompleted { get; set; }

    public List<int> WindowGeometry { get; set; } = new();
    public bool WindowLocked { get; set; }
    /// <summary>What the overlay's close button does: "ask", "hide" (to the tray) or "quit".</summary>
    public string CloseAction { get; set; } = "ask";
    /// <summary>Quit without a warning that scheduled tasks do not run then.</summary>
    public bool QuitWithSchedules { get; set; }
    /// <summary>The full view's conversation height (DIPs) set with its top edge; 0 fits the content.</summary>
    public int ExpandedReplyHeight { get; set; }

    public string PetPath { get; set; } = "";
    /// <summary>"always", "never" or "timed".</summary>
    public string PetIdleMode { get; set; } = "always";
    public int PetIdleSeconds { get; set; } = 10;
    /// <summary>When true, parking the pet against the left or right screen edge lets it tuck in and peek out on hover.</summary>
    public bool PetEdgeDock { get; set; } = true;
    /// <summary>An older version saved <see cref="WindowGeometry"/> with the pet at the right end, by a setting that is gone. The overlay converts it.</summary>
    [JsonIgnore] public bool PetWasOnRight { get; set; }

    /// <summary>Who reads replies. Empty until the user chooses. Codex reads then, because Skyreach needs its sign-in anyway.</summary>
    public string PlayingBackend
    {
        get => _playingBackend;
        set
        {
            if (value == "none" && _playingBackend is not ("" or "none")) PreviousReader = _playingBackend;
            _playingBackend = value;
        }
    }
    private string _playingBackend = "";
    /// <summary>Who read before the user turned reading off, for turning it on again.</summary>
    public string PreviousReader { get; set; } = "";
    public string WindowsVoiceId { get; set; } = "";
    public int KokoroSpeaker { get; set; }

    public string EffectivePlayingBackend(bool hasWindowsVoices) => PlayingBackend switch
    {
        "" => "codex",
        "windows" => hasWindowsVoices ? "windows" : "none",
        _ => PlayingBackend
    };

    /// <summary>Send Ogg Opus directly to Codex, or transcribe locally with sherpa-onnx.</summary>
    public string SttBackend { get; set; } = "codex";
    /// <summary>A key of <see cref="Voice.SpeechModels.All"/>; downloaded in Settings.</summary>
    public string SttModel { get; set; } = Voice.SpeechModels.XAsr;
    /// <summary>Use modified_beam_search with stt-hotwords.txt for local transducer models.</summary>
    public bool SttBeamSearch { get; set; } = true;
    /// <summary>Where speech models download from; empty picks by language (ModelScope for Chinese).</summary>
    public string SttDownloadSource { get; set; } = "";
    public string SttInputDevice { get; set; } = "";

    /// <summary>Check GitHub for a newer Skyreach shortly after each start.</summary>
    public bool CheckUpdates { get; set; } = true;
    /// <summary>Mirror酱 CDK. With one set, updates come from the mirror, which is reachable from China.</summary>
    public string MirrorCdk { get; set; } = "";

    /// <summary>The recording whose voice is copied, by every engine that can do that. "" is none.</summary>
    public string VoiceSamplePath { get => _voiceSamplePath ?? ""; set => _voiceSamplePath = value; }
    /// <summary>What is said in it, word for word.</summary>
    public string VoiceSampleText { get => _voiceSampleText ?? ""; set => _voiceSampleText = value; }
    // Null until Normalize, when the file has only the samples that audio.cpp and GPT-SoVITS each had before.
    private string? _voiceSamplePath, _voiceSampleText;

    /// <summary>A key of <see cref="Voice.AudioCppCatalog.Voices"/>, or "" until one was chosen.</summary>
    public string AudiocppModel { get; set; } = "";
    /// <summary>One of the model's own voices. "" is its first one.</summary>
    public string AudiocppSpeaker { get; set; } = "";
    /// <summary>The graphics card by name. "" is the best one.</summary>
    public string AudiocppGpu { get; set; } = "";
    /// <summary>The sample from before <see cref="VoiceSamplePath"/>. Only kept, so that nothing is lost when the two engines had different ones.</summary>
    public string AudiocppRefAudioPath { get; set; } = "";
    public string AudiocppPromptText { get; set; } = "";
    public long AudiocppSeed { get; set; } = -1;

    /// <summary>The same for GPT-SoVITS.</summary>
    public string GsvRefAudioPath { get; set; } = "";
    public string GsvPromptText { get; set; } = "";
    /// <summary>Where the user has GPT-SoVITS. "" until it was chosen, also for settings from when Skyreach installed another engine itself.</summary>
    public string GsvFolder { get; set; } = "";
    /// <summary>The two files of a trained voice. "" for both is the model that comes with GPT-SoVITS.</summary>
    public string GsvGptPath { get; set; } = "";
    public string GsvSovitsPath { get; set; } = "";
    /// <summary>The graphics card by name, or "cpu". "" is the best one that works.</summary>
    public string GsvGpu { get; set; } = "";

    /// <summary>A server with the speech API of OpenAI.</summary>
    public string RemoteTtsUrl { get; set; } = "";
    /// <summary>Encrypted for this Windows user and this server, see <see cref="Voice.RemoteSpeech.ProtectKey"/>. Never the key itself.</summary>
    public string RemoteTtsKey { get; set; } = "";
    public string RemoteTtsModel { get; set; } = "";
    public string RemoteTtsVoice { get; set; } = "";
    /// <summary>A model of the server that measures when each word is said, as audio.cpp has. "" estimates it.</summary>
    public string RemoteTtsAlignModel { get; set; } = "";

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Unknown { get; set; }

    /// <summary>Take over the sample of the engine that reads, or else of the other one. A sample and its text stay together.</summary>
    private void ShareVoiceSample()
    {
        if (_voiceSamplePath != null && _voiceSampleText != null) return;
        List<(string Path, string Text)> samples = [(AudiocppRefAudioPath, AudiocppPromptText), (GsvRefAudioPath, GsvPromptText)];
        if (PlayingBackend == "gsv" || PlayingBackend != "audiocpp" && PreviousReader == "gsv") samples.Reverse();
        _voiceSamplePath ??= samples.Select(s => s.Path).FirstOrDefault(p => p.Trim().Length > 0) ?? "";
        _voiceSampleText ??= samples.Where(s => SamePath(s.Path, _voiceSamplePath)).Select(s => s.Text).FirstOrDefault(t => t.Trim().Length > 0) ?? "";
    }

    internal static bool SamePath(string first, string second) => first.Trim().Replace('/', '\\').Equals(second.Trim().Replace('/', '\\'), StringComparison.OrdinalIgnoreCase);

    /// <summary>Replace out-of-range values with defaults, as the Python app did.</summary>
    public void Normalize()
    {
        var d = new AppSettings();
        if (Language is not ("" or "en" or "zh")) Language = d.Language;
        TaskConfirmation = Chat.TaskConfirmation.Normalize(TaskConfirmation);
        if (TaskCountdownSeconds is < Chat.TaskConfirmation.ShortestCountdown or > Chat.TaskConfirmation.LongestCountdown) TaskCountdownSeconds = d.TaskCountdownSeconds;
        if (PetIdleMode is not ("always" or "never" or "timed")) PetIdleMode = d.PetIdleMode;
        if (PetIdleSeconds is < 1 or > 3600) PetIdleSeconds = d.PetIdleSeconds;
        if (ExpandedReplyHeight is < 0 or > 10_000) ExpandedReplyHeight = 0;
        if (CloseAction is not ("ask" or "hide" or "quit")) CloseAction = d.CloseAction;
        MirrorCdk = (MirrorCdk ?? "").Trim();
        if (Voice.AudioCppCatalog.Voice(AudiocppModel ?? "") == null) AudiocppModel = "";
        (GsvRefAudioPath, GsvPromptText, GsvGpu) = (GsvRefAudioPath ?? "", GsvPromptText ?? "", GsvGpu ?? "");
        (GsvFolder, GsvGptPath, GsvSovitsPath) = ((GsvFolder ?? "").Trim(), GsvGptPath ?? "", GsvSovitsPath ?? "");
        AudiocppSpeaker ??= "";
        AudiocppGpu ??= "";
        AudiocppRefAudioPath ??= "";
        AudiocppPromptText ??= "";
        (RemoteTtsUrl, RemoteTtsKey) = ((RemoteTtsUrl ?? "").Trim(), (RemoteTtsKey ?? "").Trim());
        (RemoteTtsModel, RemoteTtsVoice, RemoteTtsAlignModel) = ((RemoteTtsModel ?? "").Trim(), (RemoteTtsVoice ?? "").Trim(), (RemoteTtsAlignModel ?? "").Trim());
        if (AudiocppSeed is < -1 or > int.MaxValue) AudiocppSeed = -1;
        if (SttBackend is not ("codex" or "sherpa")) SttBackend = d.SttBackend;
        SttModel = Voice.SpeechModels.Migrate(SttModel ?? "");
        if (Voice.SpeechModelSource.All.All(s => s.Key != SttDownloadSource)) SttDownloadSource = "";
        SttInputDevice ??= "";
        if (FreeMicMinLevel is < Voice.LevelGate.Off or > Voice.LevelGate.Highest) FreeMicMinLevel = d.FreeMicMinLevel;
        if (PlayingBackend == "web") PlayingBackend = "none";
        if (PlayingBackend is not ("codex" or "windows" or "sherpa" or "none" or "audiocpp" or "gsv" or "remote")) PlayingBackend = d.PlayingBackend;
        if (PreviousReader is not ("codex" or "windows" or "sherpa" or "audiocpp" or "gsv" or "remote")) PreviousReader = "";
        ShareVoiceSample();
        WindowsVoiceId ??= "";
        if (KokoroSpeaker < 0 || KokoroSpeaker >= Voice.KokoroSpeech.SpeakerCount) KokoroSpeaker = 0;
        if (Chat.ChatProviders.Find(DefaultProvider) == null)
        {
            // A stored Codex thread was inactive if the user last chose a provider that is gone.
            // Start those upgrades in an empty draft. "codex-desktop" was Codex too.
            if (DefaultProvider != "codex-desktop") CodexChat = "";
            DefaultProvider = Chat.ChatProviders.Default.Id;
        }
        CodexChat ??= "";
        CodexAccount = (CodexAccount ?? "").Trim().ToLowerInvariant();
        CodexAccountChats ??= new();
        CodexAccountModels ??= new();
        CompactChatAt = Chat.ChatLength.Fit(CompactChatAt);
        ClaudeChat ??= "";
        AntigravityChat ??= "";
        (CodexModel, CodexEffort) = AgentModelOf("codex", CodexModel, CodexEffort);
        (ClaudeModel, ClaudeEffort) = AgentModelOf("claude", ClaudeModel, ClaudeEffort);
        (AntigravityModel, AntigravityEffort) = AgentModelOf("antigravity", AntigravityModel, AntigravityEffort);
        SideChatApp = (SideChatApp ?? "").Trim().ToLowerInvariant();
        if (SideChatApp is not (Chat.AgentTasks.Codex or "claude" or "antigravity") && !Chat.AgentTasks.IsCodex(SideChatApp))
            SideChatApp = Chat.AgentTasks.Codex;
        (SideChatModel, SideChatEffort) = (SideChatModel?.Trim() ?? "", SideChatEffort?.Trim() ?? "");
        if (WindowGeometry.Count is not (0 or 4)) WindowGeometry = new();
        // From here on both are set, and changing one never moves the other.
        (HotkeyTalk, HotkeyFreeMic) = (HotkeyTalk, HotkeyFreeMic);
        // Before the switch, "No screenshot" in the picker was the way to share nothing. That choice stays.
        if (Unknown?.TryGetValue("capture_source", out var source) == true && source.ValueKind == JsonValueKind.String && source.GetString() == "none")
            AutoScreenshots = false;
        PetWasOnRight |= Unknown?.TryGetValue("pet_position", out var side) == true && side.ValueKind == JsonValueKind.String && side.GetString() == "bottom_right";
        Unmigrated ??= Guide.GuideMigration.Collect(Unknown);
        Unknown = null;
    }

    /// <summary>
    /// Older versions had one choice for the main chat and one for tasks. What the user picked goes before Default, and the main chat's pick before
    /// the one for tasks. A model and its level stay together.
    /// </summary>
    private (string? Model, string Effort) AgentModelOf(string app, string? model, string? effort)
    {
        (model, effort) = (model?.Trim(), effort?.Trim() ?? "");
        if (model == null && effort.Length == 0 && Unknown != null)
        {
            string? Old(string key) => Unknown.TryGetValue($"{app}_{key}", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()!.Trim() : null;
            var (chat, chatEffort, task, taskEffort) = (Old("chat_model"), Old("chat_effort") ?? "", Old("task_model") ?? "", Old("task_effort") ?? "");
            var (chatPicked, taskPicked) = (chat is { Length: > 0 } || chatEffort.Length > 0, task.Length > 0 || taskEffort.Length > 0);
            (model, effort) = chatPicked || !taskPicked ? (chat, chatEffort) : (task, taskEffort);
            if (chatPicked && taskPicked && (chat ?? "", chatEffort) != (task, taskEffort))
                Log.Info($"{app} has one model now: \"{chat}\" {chatEffort} of the main chat. The one for tasks was \"{task}\" {taskEffort}.");
        }
        return (effort.Length > 0 ? model ?? "" : model, effort);
    }
}

/// <summary>Loads and saves <see cref="AppSettings"/> as JSON; saves are debounced and atomic.</summary>
public sealed class SettingsStore
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    private readonly string _path;
    private readonly object _gate = new();
    private Timer? _saveTimer;

    public AppSettings Settings { get; }
    public bool IsFirstRun { get; }
    public event Action? Changed;

    public SettingsStore(string? path = null)
    {
        _path = path ?? AppPaths.ConfigFile;
        var source = File.Exists(_path) ? _path : path is null && File.Exists(AppPaths.LegacyConfigFile) ? AppPaths.LegacyConfigFile : null;
        IsFirstRun = source is null;
        var pending = ReadPending() is { } changes ? Read(source, changes) : null;
        Settings = pending ?? Read(source) ?? new AppSettings();
        Settings.Normalize();
        if (source == AppPaths.LegacyConfigFile)
        {
            // It was the setup of another program, which had fewer permissions to agree to.
            Settings.SetupCompleted = false;
            Log.Info($"Imported settings from {source}");
            SaveNow();
        }
        if (pending is not null && SaveNow()) DeletePending();
    }

    /// <summary>
    /// Settings for the next start, with the keys of config.json. A running Skyreach writes back everything it has in memory, so what
    /// another program puts into config.json is lost. This file is applied once, over the saved settings, and then deleted.
    /// </summary>
    private string PendingFile => System.IO.Path.ChangeExtension(_path, ".pending.json");

    private JsonObject? ReadPending()
    {
        if (!File.Exists(PendingFile)) return null;
        try { return JsonNode.Parse(File.ReadAllText(PendingFile)) as JsonObject; }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            Log.Warning($"The settings in {PendingFile} could not be read: {error.Message}");
            return null;
        }
    }

    /// <summary>Changes that were written for a version in which each engine had its own sample are meant for the one that all share now.</summary>
    private static void ShareVoiceSample(JsonObject all, JsonObject changes)
    {
        const string path = "voice_sample_path", text = "voice_sample_text";
        if (changes.ContainsKey(path) || changes.ContainsKey(text)) return;
        var engines = new[] { (Reader: "audiocpp", Path: "audiocpp_ref_audio_path", Text: "audiocpp_prompt_text"), (Reader: "gsv", Path: "gsv_ref_audio_path", Text: "gsv_prompt_text") }
            .Where(e => changes.ContainsKey(e.Path) || changes.ContainsKey(e.Text)).OrderByDescending(e => e.Reader == (string?)all["playing_backend"]).ToList();
        if (engines.Count == 0) return;
        var (_, oldPath, oldText) = engines[0];
        if ((string?)all[path] is not { } shared)
        {
            // Nothing is shared yet, so the engine's own values are complete.
            if ((string?)all[oldPath] is { Length: > 0 } sample) (all[path], all[text]) = (sample, (string?)all[oldText] ?? "");
            return;
        }
        if (changes.ContainsKey(oldPath)) all[path] = (string?)changes[oldPath] ?? "";
        if (changes.ContainsKey(oldText)) all[text] = (string?)changes[oldText] ?? "";
        // The text of another recording would be wrong.
        else if (!AppSettings.SamePath(shared, (string?)all[path] ?? "")) all[text] = "";
    }

    private void DeletePending()
    {
        try { File.Delete(PendingFile); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Log.Warning($"{PendingFile} could not be deleted: {error.Message}"); }
    }

    private static AppSettings? Read(string? path, JsonObject? changes = null)
    {
        if (path is null && changes is null) return null;
        try
        {
            if (changes is null)
            {
                using var stream = File.OpenRead(path!);
                return JsonSerializer.Deserialize<AppSettings>(stream, JsonOptions);
            }
            var options = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
            var all = path is null ? [] : JsonNode.Parse(File.ReadAllText(path), documentOptions: options)!.AsObject();
            foreach (var (key, value) in changes) all[key] = value?.DeepClone();
            ShareVoiceSample(all, changes);
            var settings = all.Deserialize<AppSettings>(JsonOptions);
            Log.Info($"Applied the settings that waited for this start: {string.Join(", ", changes.Select(c => c.Key))}");
            return settings;
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Log.Warning($"Settings at {path} could not be read; using defaults: {error.Message}");
            return null;
        }
    }

    public string Path => _path;

    /// <summary>Apply a change and save shortly after, so bursts of edits write once.</summary>
    public void Update(Action<AppSettings> change)
    {
        lock (_gate)
        {
            change(Settings);
            Settings.Normalize();
            _saveTimer ??= new Timer(_ => SaveNow());
            _saveTimer.Change(400, Timeout.Infinite);
        }
        Changed?.Invoke();
    }

    /// <returns>Whether the file was written.</returns>
    public bool SaveNow()
    {
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_path)!);
                var temporary = _path + ".tmp";
                File.WriteAllText(temporary, JsonSerializer.Serialize(Settings, JsonOptions));
                File.Move(temporary, _path, overwrite: true);
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Log.Error("Unable to save settings", error);
                return false;
            }
        }
    }
}
