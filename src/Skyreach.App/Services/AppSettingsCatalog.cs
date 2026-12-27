using System.Globalization;
using Skyreach.App.ViewModels;
using Skyreach.Core.Chat;
using Skyreach.Core.Configuration;
using Skyreach.Core.Localization;
using Skyreach.Core.Pets;
using Skyreach.Core.Voice;

namespace Skyreach.App.Services;

/// <summary>When a change made by the chat may apply. A reply, its voice or the user's speech must not be cut off by it.</summary>
internal enum Timing { Now, AfterSpeech, AfterReply }

internal sealed record SettingChoice(string Value, string? Name = null);

/// <summary>The settings as a change would leave them, with those that are not in <see cref="AppSettings"/>.</summary>
internal sealed class SettingsDraft(AppSettings values)
{
    public AppSettings Values { get; } = values;
    public bool StartWithWindows { get; set; }
    /// <summary>"" until the list was loaded.</summary>
    public string CodexVoice { get; set; } = "";
}

/// <summary>One setting that Skyreach's own chat can read and change.</summary>
internal sealed record AppSetting(string Key, string Group, string Description)
{
    /// <summary>The names in <see cref="AppSettings"/> that it covers. Empty for one that is kept elsewhere.</summary>
    public IReadOnlyList<string> Properties { get; init; } = [];
    public required Func<SettingsDraft, string> Read { get; init; }
    /// <summary>Writes a value into the draft. Returns what is wrong with it, or null.</summary>
    public required Func<SettingsDraft, string, string?> Write { get; init; }
    public Func<IEnumerable<SettingChoice>>? Choices { get; init; }
    /// <summary>When the user has to agree in the chat first, for the list.</summary>
    public string? ConfirmRule { get; init; }
    /// <summary>What the user has to agree to, or null when this change needs no question.</summary>
    public Func<SettingsDraft, SettingsDraft, string?> Confirm { get; init; } = (_, _) => null;
    public Timing Timing { get; init; }
    /// <summary>Goes on in the background after the change.</summary>
    public bool Starts { get; init; }
    /// <summary>Applies the draft in place of a copy into the settings. False when it has to be tried again.</summary>
    public Func<SettingsDraft, bool>? Commit { get; init; }
    /// <summary>After the values are saved.</summary>
    public Action? Apply { get; init; }

    public void Copy(AppSettings from, AppSettings to)
    {
        foreach (var name in Properties)
        {
            var property = typeof(AppSettings).GetProperty(name)!;
            property.SetValue(to, property.GetValue(from));
        }
    }

    public void Copy(SettingsDraft from, SettingsDraft to)
    {
        Copy(from.Values, to.Values);
        if (Key == AppSettingsCatalog.StartWithWindows) to.StartWithWindows = from.StartWithWindows;
        if (Key == AppSettingsCatalog.CodexVoice) to.CodexVoice = from.CodexVoice;
    }
}

/// <summary>
/// Every setting that the chat can change, with its rules. A setting that belongs to nobody here or in <see cref="NotOffered"/> fails a test, so
/// a new one cannot be forgotten or become reachable by accident.
/// </summary>
internal sealed class AppSettingsCatalog
{
    public const string StartWithWindows = "start_with_windows", CodexVoice = "codex_voice", ChatAgent = "chat_agent",
        SttModel = "stt_model", SttBackend = "stt_backend", PlayingBackend = "playing_backend", AudioCppModel = "audiocpp_model", GsvFolder = "gsv_folder", GsvGpt = "gsv_gpt_path", GsvSovits = "gsv_sovits_path", FreeMic = "free_mic", HotkeyTalk = "hotkey_talk", HotkeyFreeMic = "hotkey_free_mic";

    /// <summary>The properties that the chat does not get as settings, and why.</summary>
    public static readonly IReadOnlyDictionary<string, string> NotOffered = new Dictionary<string, string>
    {
        [nameof(AppSettings.Version)] = "Internal.",
        [nameof(AppSettings.SetupCompleted)] = "Internal.",
        [nameof(AppSettings.PreviousReader)] = "Remembered by playing_backend.",
        [nameof(AppSettings.Unmigrated)] = "Internal.",
        [nameof(AppSettings.AudiocppRefAudioPath)] = "From before voice_sample_path and voice_sample_text.",
        [nameof(AppSettings.AudiocppPromptText)] = "From before voice_sample_path and voice_sample_text.",
        [nameof(AppSettings.GsvRefAudioPath)] = "From before voice_sample_path and voice_sample_text.",
        [nameof(AppSettings.GsvPromptText)] = "From before voice_sample_path and voice_sample_text.",
        [nameof(AppSettings.Unknown)] = "Internal.",
        [nameof(AppSettings.PetWasOnRight)] = "Internal.",
        [nameof(AppSettings.WindowGeometry)] = "The user places the window with the mouse.",
        [nameof(AppSettings.ExpandedReplyHeight)] = "The user sizes the window with the mouse.",
        [nameof(AppSettings.CodexChat)] = "Internal. open_chat opens a chat.",
        [nameof(AppSettings.CodexAccountChats)] = "Internal. open_chat opens a chat.",
        [nameof(AppSettings.CodexAccountModels)] = "Exposed per Codex account as codex@<id>_model and codex@<id>_effort.",
        [nameof(AppSettings.ClaudeChat)] = "Internal. open_chat opens a chat.",
        [nameof(AppSettings.AntigravityChat)] = "Internal. open_chat opens a chat.",
        [nameof(AppSettings.MirrorCdk)] = "A secret. Only whether it is set is told.",
        [nameof(AppSettings.RemoteTtsKey)] = "A secret. Only whether it is set is told.",
        [nameof(AppSettings.RemoteTtsUrl)] = "Decides who gets the text of every reply, so only the user enters it.",
        [nameof(AppSettings.QuitWithSchedules)] = "Belongs to a question that Skyreach asks when it quits."
    };

    public IReadOnlyList<AppSetting> All { get; }
    public AppSetting? Find(string key) => All.FirstOrDefault(s => s.Key == key.Trim());

    private readonly AppHost _host;

    /// <param name="saveCodexVoice">Starts to save a voice in the user's Codex account.</param>
    /// <param name="codexVoices">The voices of the account, or null until they were loaded.</param>
    public AppSettingsCatalog(AppHost host, OverlayViewModel vm, Func<CodexVoiceList?> codexVoices, Action<string> saveCodexVoice)
    {
        _host = host;
        void Chat() => host.RefreshChatSettings();
        void Reader() => host.ApplyReader();
        All =
        [
            // General
            Text("language", AppTools.General, "Skyreach's language.", nameof(AppSettings.Language), s => s.Language, (s, v) => s.Language = v,
                () => [new("", "follow Windows"), new("en", "English"), new("zh", "简体中文")]) with { Apply = host.ApplyLanguage },
            new(StartWithWindows, AppTools.General, "Start Skyreach when the user signs in to Windows.")
            {
                Read = d => Bool(d.StartWithWindows), Write = (d, v) => ParseBool(v, on => d.StartWithWindows = on), Choices = Booleans,
                Commit = d => { host.Platform.Desktop.StartWithSystem = d.StartWithWindows; host.Store.Update(_ => { }); return true; }
            },
            Switch("auto_hide", AppTools.General, "Hide the overlay when nothing is going on.", nameof(AppSettings.AutoHide), s => s.AutoHide, (s, v) => s.AutoHide = v),
            Switch("window_locked", AppTools.General, "Lock the overlay's position.", nameof(AppSettings.WindowLocked), s => s.WindowLocked, (s, v) => s.WindowLocked = v),
            Text("close_action", AppTools.General, "What the overlay's close button does.", nameof(AppSettings.CloseAction), s => s.CloseAction, (s, v) => s.CloseAction = v,
                () => [new("ask", "ask every time"), new("hide", "hide to the tray"), new("quit", "quit Skyreach")]),
            new("pet", AppTools.General, "The pet in the overlay.")
            {
                Properties = [nameof(AppSettings.PetPath)], Choices = () => Pets().Select(p => new SettingChoice(p.DisplayName)),
                Read = d => Pets().FirstOrDefault(p => SameFolder(p.Directory, d.Values.PetPath.Length > 0 ? d.Values.PetPath : PetCatalog.DefaultPetDirectory))?.DisplayName ?? "",
                Write = (d, v) => Choose(v, Pets().Select(p => new SettingChoice(p.Directory, p.DisplayName)), folder => d.Values.PetPath = folder)
            },
            Text("pet_idle_mode", AppTools.General, "Whether the pet moves while nothing is going on.", nameof(AppSettings.PetIdleMode), s => s.PetIdleMode, (s, v) => s.PetIdleMode = v,
                () => [new("always", "always animate"), new("timed", "animate for pet_idle_seconds, then rest"), new("never", "stay still")]),
            Number("pet_idle_seconds", AppTools.General, "How long the pet moves with pet_idle_mode timed.", nameof(AppSettings.PetIdleSeconds), 1, 3600, s => s.PetIdleSeconds, (s, v) => s.PetIdleSeconds = v),
            Switch("capture_cursor", AppTools.General, "Show the mouse pointer in screenshots.", nameof(AppSettings.CaptureCursor), s => s.CaptureCursor, (s, v) => s.CaptureCursor = v),
            Switch("check_updates", AppTools.General, "Look for a newer Skyreach when the settings window opens.", nameof(AppSettings.CheckUpdates), s => s.CheckUpdates, (s, v) => s.CheckUpdates = v),

            // Shortcuts
            Hotkey(HotkeyTalk, "Hold to talk, release to send.", "Hold to talk", nameof(AppSettings.HotkeyTalk), s => s.HotkeyTalk, (s, v) => s.HotkeyTalk = v),
            Hotkey(HotkeyFreeMic, "Turns free mic on and off.", "Free mic", nameof(AppSettings.HotkeyFreeMic), s => s.HotkeyFreeMic, (s, v) => s.HotkeyFreeMic = v),

            // Chat
            new(ChatAgent, AppTools.ChatGroup, "The agent that runs Skyreach's main chat. Each one keeps its own model. After a change, another agent answers the user, not you. It gets the latest part of this conversation.")
            {
                Properties = [nameof(AppSettings.DefaultProvider), nameof(AppSettings.CodexAccount)], Choices = () => ChatProviders.All.Select(p => new SettingChoice(p.Id, p.Name)),
                Read = d => ChatProviders.Find(d.Values.DefaultProvider, d.Values.CodexAccount)?.Id ?? d.Values.DefaultProvider,
                Write = (d, v) => Choose(v, ChatProviders.All.Select(p => new SettingChoice(p.Id, p.Name)), id =>
                {
                    var picked = ChatProviders.Find(id)!;
                    d.Values.DefaultProvider = picked.StorageId;
                    if (picked.StorageId == CodexAppServerBackend.Id) d.Values.CodexAccount = picked.AccountId;
                }),
                Timing = Timing.AfterReply, Commit = d => host.SwitchProvider(ChatProviders.Find(d.Values.DefaultProvider, d.Values.CodexAccount)!)
            },
            .. ChatProviders.All.SelectMany(p => AgentModel(p, host.ApplyModels)),
            Number("compact_chat_at", AppTools.ChatGroup, "The size in tokens from which Skyreach shortens this chat in a pause after a reply, with every agent. The chat keeps a summary, and the user still sees every message. The default is the lowest. Higher keeps more detail and uses more of the plan.",
                nameof(AppSettings.CompactChatAt), ChatLength.Least, ChatLength.Most, s => s.CompactChatAt, (s, v) => s.CompactChatAt = v) with { Apply = Chat },
            Text("side_chat_app", AppTools.ChatGroup, "The agent that runs side chats, which look something up for you. Applies to the next side chat.",
                nameof(AppSettings.SideChatApp), s => s.SideChatApp, (s, v) => s.SideChatApp = v,
                () => ChatProviders.All.Select(p => new SettingChoice(p.App, p.Name))) with { Apply = Chat },
            Any("side_chat_model", "The model of side chats, which look something up for you. Without this model, they use what the chosen side chat agent is set to.", nameof(AppSettings.SideChatModel), s => s.SideChatModel, (s, v) => s.SideChatModel = v, Chat),
            Any("side_chat_effort", "The thinking level of side chats.", nameof(AppSettings.SideChatEffort), s => s.SideChatEffort, (s, v) => s.SideChatEffort = v, Chat),
            Switch("pc_control", AppTools.ChatGroup, "Let this chat and Codex project tasks explicitly requesting local verification see and operate this PC. On from the next message, off at once.", nameof(AppSettings.PcControl), s => s.PcControl, (s, v) => s.PcControl = v) with
            {
                ConfirmRule = "to turn it on", Apply = Chat,
                Confirm = (before, after) => after.Values.PcControl && !before.Values.PcControl
                    ? "Turns on PC control. From the next message on, this chat and Codex project tasks requesting local verification can see and operate every window without asking each time." : null
            },
            Switch("agent_tasks", AppTools.ChatGroup, "Let this chat read the user's other Codex, Claude Code and Antigravity chats and give them work. Scheduled tasks need it too. On from the next message, off at once. Running tasks go on. The settings window only offers to turn it on again.",
                nameof(AppSettings.AgentTasks), s => s.AgentTasks, (s, v) => s.AgentTasks = v) with
            {
                ConfirmRule = "to turn it on", Apply = Chat,
                Confirm = (before, after) => after.Values.AgentTasks && !before.Values.AgentTasks
                    ? "Turns on work in other chats. From the next message on, this chat can read the user's other Codex, Claude Code and Antigravity chats and send them tasks, which run there without asking for approval." : null
            },
            Switch("prefer_quota", AppTools.ChatGroup, "Choose the agent with the most remaining quota for new project tasks without an explicit agent and automatic schedules. Off uses the project’s recent agent.",
                nameof(AppSettings.PreferQuota), s => s.PreferQuota, (s, v) => s.PreferQuota = v) with { Apply = Chat },
            Text("task_confirmation", AppTools.ChatGroup, "Whether tasks for other projects pause for confirmation or a countdown before launching. Applies to the next message.",
                nameof(AppSettings.TaskConfirmation), s => s.TaskConfirmation, (s, v) => s.TaskConfirmation = v,
                () => [new(TaskConfirmation.Smart, "confirm larger tasks, countdown for medium ones"), new(TaskConfirmation.Immediate, "always send immediately"), new(TaskConfirmation.Always, "always confirm before sending")])
                with { Apply = Chat },
            Number("task_countdown_seconds", AppTools.ChatGroup, "How long a medium task counts down before it is sent, with task_confirmation smart. The countdown starts when the reply has been read aloud and pauses while the user speaks. Applies to the next countdown.",
                nameof(AppSettings.TaskCountdownSeconds), TaskConfirmation.ShortestCountdown, TaskConfirmation.LongestCountdown, s => s.TaskCountdownSeconds, (s, v) => s.TaskCountdownSeconds = v)
                with { Apply = Chat },
            Switch("auto_screenshots", AppTools.ChatGroup, "While the user speaks, keep pictures of the screen that you can look at with list_snapshots.", nameof(AppSettings.AutoScreenshots), s => s.AutoScreenshots, (s, v) => s.AutoScreenshots = v) with
            {
                Commit = d => { vm.AutoScreenshots = d.Values.AutoScreenshots; return true; }
            },
            Switch("built_in_guide", AppTools.ChatGroup, "Skyreach's own guide for this chat, such as leading with the answer and handling dictation. The user's AGENTS.md applies either way.",
                nameof(AppSettings.BuiltInGuide), s => s.BuiltInGuide, (s, v) => s.BuiltInGuide = v) with { Apply = Chat },
            Switch("learn_preferences", AppTools.ChatGroup, "Keep notes about the user in AGENTS.md, use them, and review new messages once a day when Skyreach starts. Turning it off keeps the notes.",
                nameof(AppSettings.LearnPreferences), s => s.LearnPreferences, (s, v) => s.LearnPreferences = v) with { Apply = host.ApplyLearning },

            // Recording
            Switch(FreeMic, AppTools.Recording, "Free mic: the microphone stays open and the user just speaks.", nameof(AppSettings.FreeMic), s => s.FreeMic, (s, v) => s.FreeMic = v) with
            {
                Commit = d => { vm.SetFreeMic(d.Values.FreeMic); return true; }
            },
            Switch("free_mic_headphones", AppTools.Recording, "The user wears headphones, so free mic may listen while sound plays.", nameof(AppSettings.FreeMicHeadphones), s => s.FreeMicHeadphones, (s, v) => s.FreeMicHeadphones = v)
                with { Timing = Timing.AfterSpeech },
            Number("free_mic_min_level", AppTools.Recording, $"Free mic ignores quieter sound, in dB. {LevelGate.Off} hears everything.", nameof(AppSettings.FreeMicMinLevel), LevelGate.Off, LevelGate.Highest, s => s.FreeMicMinLevel, (s, v) => s.FreeMicMinLevel = v),
            Text(SttBackend, AppTools.Recording, "Who turns speech into text.", nameof(AppSettings.SttBackend), s => s.SttBackend, (s, v) => s.SttBackend = v,
                () => [new("codex", "the agent hears the recording itself, if it can"), new("sherpa", "stt_model on this PC")]) with { Timing = Timing.AfterSpeech, Apply = host.PreloadSpeech },
            new(SttModel, AppTools.Recording, "The speech recognition model on this PC. It has to be installed. With stt_backend codex it only shows what was said.")
            {
                Properties = [nameof(AppSettings.SttModel)], Choices = () => SpeechModels.Choices(host.Settings.SttModel).Select(m => new SettingChoice(m.Key, m.Label)),
                Read = d => d.Values.SttModel, Write = (d, v) => Choose(v, SpeechModels.Choices(host.Settings.SttModel).Select(m => new SettingChoice(m.Key, m.Label)), key => d.Values.SttModel = key),
                Timing = Timing.AfterSpeech, Apply = host.PreloadSpeech
            },
            Text("stt_download_source", AppTools.Recording, "Where speech models are downloaded from first.", nameof(AppSettings.SttDownloadSource), s => s.SttDownloadSource, (s, v) => s.SttDownloadSource = v,
                () => SpeechModelSource.All.Select(s => new SettingChoice(s.Key, s.Label)).Prepend(new("", "chosen by language"))),
            Switch("stt_beam_search", AppTools.Recording, "Use modified beam search and stt-hotwords.txt to improve English and technical term accuracy in local recognition.", nameof(AppSettings.SttBeamSearch), s => s.SttBeamSearch, (s, v) => s.SttBeamSearch = v)
                with { Apply = host.ApplySpeechSettings },
            Text("stt_input_device", AppTools.Recording, "The microphone.", nameof(AppSettings.SttInputDevice), s => s.SttInputDevice, (s, v) => s.SttInputDevice = v,
                () => host.Dictation.InputDevices().Select(n => new SettingChoice(n)).Prepend(new("", "Windows default"))) with { Timing = Timing.AfterSpeech },

            // Reading
            Text(PlayingBackend, AppTools.Reading, "Who reads replies aloud.", nameof(AppSettings.PlayingBackend), s => s.EffectivePlayingBackend(host.Platform.SystemVoices.Count > 0), (s, v) => s.PlayingBackend = v,
                () => [new("codex", "Codex Read Aloud, only with Codex as the agent"), new("windows", "a Windows voice"), new("sherpa", "Kokoro on this PC"), new("audiocpp", "audio.cpp with audiocpp_model on this PC"), new("gsv", "GPT-SoVITS in gsv_folder on this PC, which copies the voice of voice_sample_path"), new("remote", "the voice server that the user entered in the settings window"), new("none", "nobody")])
                with { Timing = Timing.AfterReply, Apply = Reader },
            new("windows_voice", AppTools.Reading, "The voice for playing_backend windows.")
            {
                Properties = [nameof(AppSettings.WindowsVoiceId)], Choices = () => host.Platform.SystemVoices.Select(v => new SettingChoice(v.Device, v.Language)),
                Read = d => (host.Platform.SystemVoices.FirstOrDefault(v => v.Id == d.Values.WindowsVoiceId) ?? host.Platform.SystemVoices.FirstOrDefault())?.Device ?? "",
                Write = (d, v) => Choose(v, host.Platform.SystemVoices.Select(x => new SettingChoice(x.Id, x.Device)), id => d.Values.WindowsVoiceId = id), Timing = Timing.AfterReply, Apply = Reader
            },
            new("kokoro_speaker", AppTools.Reading, "The voice for playing_backend sherpa.")
            {
                Properties = [nameof(AppSettings.KokoroSpeaker)], Choices = () => KokoroSpeaker.All.Select(v => new SettingChoice(v.Code, $"{v.Name}{(v.ChineseName is { } name ? $" {name}" : "")}, {(v.IsFemale ? "female" : "male")}, {v.Language}")),
                Read = d => KokoroSpeaker.All[d.Values.KokoroSpeaker].Code, Write = WriteSpeaker, Timing = Timing.AfterReply, Apply = Reader
            },
            Text(AudioCppModel, AppTools.Reading, "The voice model for playing_backend audiocpp. It has to be installed.", nameof(AppSettings.AudiocppModel), s => s.AudiocppModel, (s, v) => s.AudiocppModel = v,
                () => AudioCppCatalog.Voices.Select(v => new SettingChoice(v.Key, v.Download.Label)).Prepend(new("", "none chosen yet"))) with { Timing = Timing.AfterReply, Apply = Reader },
            new("audiocpp_speaker", AppTools.Reading, "The voice, for an audiocpp_model that has its own voices. \"\" is its first one.")
            {
                Properties = [nameof(AppSettings.AudiocppSpeaker)], Choices = () => Speakers(host.Settings), Read = d => d.Values.AudiocppSpeaker,
                Write = (d, v) => Speakers(d.Values).ToList() is var speakers && (speakers.Count > 0 || v.Trim().Length == 0) ? Choose(v, speakers.Prepend(new("")), id => d.Values.AudiocppSpeaker = id)
                    : "This audiocpp_model has no voices of its own. It copies voice_sample_path.",
                Timing = Timing.AfterReply, Apply = Reader
            },
            new("voice_sample_path", AppTools.Reading, "The full path of a recording of 3 to 10 seconds (wav, mp3, flac or ogg), whose voice is copied. GPT-SoVITS and an audiocpp_model without its own voices share it. \"\" means none; then GPT-SoVITS cannot read, and with audio.cpp each sentence can sound like somebody else.")
            {
                Properties = [nameof(AppSettings.VoiceSamplePath)], Read = d => d.Values.VoiceSamplePath, Timing = Timing.AfterReply, Apply = Reader,
                Write = (d, v) =>
                {
                    v = v.Trim();
                    if (v.Length > 0 && !(Path.IsPathFullyQualified(v) && File.Exists(v))) return "There is no such file.";
                    d.Values.VoiceSamplePath = v;
                    return null;
                }
            },
            new("voice_sample_text", AppTools.Reading, "What is said in voice_sample_path, word for word. GPT-SoVITS needs it, and it makes the copy of audio.cpp better.")
            {
                Properties = [nameof(AppSettings.VoiceSampleText)], Read = d => d.Values.VoiceSampleText, Write = (d, v) => { d.Values.VoiceSampleText = v.Trim(); return null; },
                Timing = Timing.AfterReply, Apply = Reader
            },
            Text("audiocpp_gpu", AppTools.Reading, "The graphics card for audio.cpp.", nameof(AppSettings.AudiocppGpu), s => s.AudiocppGpu, (s, v) => s.AudiocppGpu = v,
                () => (host.SpeechModelFiles.Fit?.Cards ?? []).Select(name => new SettingChoice(name)).Prepend(new("", "the best one"))) with { Timing = Timing.AfterReply, Apply = Reader },
            Number("audiocpp_seed", AppTools.Reading, "The same number makes audio.cpp read the same text in the same way. -1 is a new one each time.", nameof(AppSettings.AudiocppSeed), -1, int.MaxValue,
                s => (int)s.AudiocppSeed, (s, v) => s.AudiocppSeed = v) with { Timing = Timing.AfterReply, Apply = Reader },
            new(GsvFolder, AppTools.Reading, "The full path of the folder of a GPT-SoVITS that is already on this PC, the one with go-webui.bat and runtime\\python.exe. Skyreach runs the Python in it. \"\" is none.")
            {
                Properties = [nameof(AppSettings.GsvFolder)], ConfirmRule = "to choose a folder", Read = d => d.Values.GsvFolder, Timing = Timing.AfterReply, Apply = Reader,
                Write = (d, v) =>
                {
                    v = v.Trim();
                    if (v.Length > 0 && GptSovitsSettings.FolderProblem(v) is { } problem) return problem;
                    d.Values.GsvFolder = v;
                    return null;
                },
                Confirm = (before, after) => after.Values.GsvFolder.Length == 0 || before.Values.GsvFolder == after.Values.GsvFolder ? null : $"Skyreach runs the GPT-SoVITS in {after.Values.GsvFolder}, with the Python there, to read replies aloud."
            },
            Free(GsvGpt, "The full path of the GPT weights (.ckpt) of a trained GPT-SoVITS voice. Change it together with gsv_sovits_path. \"\" for both is the model that comes with GPT-SoVITS.",
                nameof(AppSettings.GsvGptPath), s => s.GsvGptPath, (s, v) => s.GsvGptPath = v),
            Free(GsvSovits, "The full path of the SoVITS weights (.pth) of the same voice.", nameof(AppSettings.GsvSovitsPath), s => s.GsvSovitsPath, (s, v) => s.GsvSovitsPath = v),
            Text("gsv_gpu", AppTools.Reading, "What GPT-SoVITS runs on.", nameof(AppSettings.GsvGpu), s => s.GsvGpu, (s, v) => s.GsvGpu = v,
                () => host.SpeechModelFiles.NvidiaNames.Select(name => new SettingChoice(name)).Prepend(new("", "the best graphics card that works")).Append(new(GptSovitsSettings.Processor, "the processor"))) with { Timing = Timing.AfterReply, Apply = Reader },
            Free("remote_tts_model", "The model of the voice server, for playing_backend remote.", nameof(AppSettings.RemoteTtsModel), s => s.RemoteTtsModel, (s, v) => s.RemoteTtsModel = v),
            Free("remote_tts_voice", "The voice, by the name that the voice server uses. \"\" leaves it to the server.", nameof(AppSettings.RemoteTtsVoice), s => s.RemoteTtsVoice, (s, v) => s.RemoteTtsVoice = v),
            Free("remote_tts_align_model", "A model of an audio.cpp voice server that measures when each word is said, for exact subtitles. \"\" estimates it.", nameof(AppSettings.RemoteTtsAlignModel),
                s => s.RemoteTtsAlignModel, (s, v) => s.RemoteTtsAlignModel = v),
            new(CodexVoice, AppTools.Reading, "The voice of Codex Read Aloud. It belongs to the user's ChatGPT account. Call load_codex_voices first, which takes some seconds.")
            {
                ConfirmRule = "always", Starts = true, Choices = () => codexVoices()?.Speakers.Select(v => new SettingChoice(v.Id, $"{v.Name}, {v.Accent}")) ?? [],
                Read = d => d.CodexVoice,
                Write = (d, v) => codexVoices() is not { } list ? "Call app_action load_codex_voices first, then list_settings."
                    : Choose(v, list.Speakers.Select(s => new SettingChoice(s.Id, s.Name)), id => d.CodexVoice = id),
                Confirm = (before, after) => before.CodexVoice == after.CodexVoice ? null
                    : $"Changes the voice of the whole ChatGPT account to {codexVoices()?.Speakers.FirstOrDefault(s => s.Id == after.CodexVoice)?.Name ?? after.CodexVoice}, also for voice chats in ChatGPT and on other devices.",
                Commit = d => { saveCodexVoice(d.CodexVoice); return true; }
            }
        ];

        AppSetting Free(string key, string description, string property, Func<AppSettings, string> read, Action<AppSettings, string> write) => new(key, AppTools.Reading, description)
        {
            Properties = [property], Read = d => read(d.Values), Write = (d, v) => { write(d.Values, v.Trim()); return null; }, Timing = Timing.AfterReply, Apply = Reader
        };
    }

    /// <summary>The app and the names of its model and level that a setting is about, or null.</summary>
    public static (string App, string Model, string Effort)? ModelOf(string key, string? sideApp = null)
    {
        if (key is "side_chat_model" or "side_chat_effort") return (string.IsNullOrWhiteSpace(sideApp) ? "codex" : sideApp, "side_chat_model", "side_chat_effort");
        return ChatProviders.All.FirstOrDefault(p => key == ModelKey(p) || key == EffortKey(p)) is { } provider ? (provider.App, ModelKey(provider), EffortKey(provider)) : null;
    }

    private static string ModelKey(ChatProvider provider) => provider.App + "_model";
    private static string EffortKey(ChatProvider provider) => provider.App + "_effort";

    /// <summary>What only shows when all changes are made: shortcuts that collide, and engines that are not ready.</summary>
    /// <param name="changed">The settings that the change is about.</param>
    public string? Check(SettingsDraft draft, IReadOnlySet<string> changed)
    {
        var s = draft.Values;
        if ((changed.Contains(HotkeyTalk) || changed.Contains(HotkeyFreeMic)) && _host.Platform.Hotkeys.Conflict(s.HotkeyTalk, s.HotkeyFreeMic))
            return $"{HotkeyTalk} \"{s.HotkeyTalk}\" and {HotkeyFreeMic} \"{s.HotkeyFreeMic}\" use the same key. One key cannot do both.";
        var sameAgent = (ChatProviders.Find(s.DefaultProvider, s.CodexAccount)?.Id ?? s.DefaultProvider) == _host.Provider.Id;
        if (changed.Contains(SttBackend) && s.SttBackend == "codex" && sameAgent && _host.Chat is not IAudioChat)
            return $"{_host.ChatName} cannot hear recordings, so stt_backend has to stay sherpa.";
        var transcribes = s.SttBackend == "sherpa" || sameAgent && _host.Chat is not IAudioChat;
        if ((changed.Contains(SttModel) || changed.Contains(SttBackend) && s.SttBackend == "sherpa" || changed.Contains(FreeMic) && s.FreeMic && transcribes)
            && SpeechModels.Get(s.SttModel) is var model && !SpeechModels.IsInstalled(model))
            return $"The speech model {model.Label} is not installed. Use app_action {AppTools.DownloadModel} with model {model.Key} first, or choose an installed one.";
        if (changed.Contains(AudioCppModel) && AudioCppCatalog.Voice(s.AudiocppModel) is { } voice && !SpeechModels.IsInstalled(voice.Download))
            return $"The voice model {voice.Download.Label} is not installed. Use app_action {AppTools.DownloadModel} with model {voice.Key} first, or choose an installed one.";
        if ((changed.Contains(GsvGpt) || changed.Contains(GsvSovits)) && GptSovitsSettings.WeightsProblem(s.GsvGptPath, s.GsvSovitsPath) is { } weights) return weights;
        if (!changed.Contains(PlayingBackend)) return null;
        return s.PlayingBackend switch
        {
            "codex" when sameAgent && _host.Chat is not ICodexVoiceChat => $"Codex Read Aloud only reads what Codex wrote. The agent is {_host.ChatName}.",
            "windows" when _host.Platform.SystemVoices.Count == 0 => "Windows has no voices.",
            "sherpa" when !SpeechModels.IsInstalled(KokoroSpeech.Model) => $"Kokoro is not installed. Use app_action {AppTools.DownloadModel} with model {KokoroSpeech.Model.Key} first.",
            "audiocpp" when AudioCppStatus(s) is { Ok: false } status => $"audio.cpp is not ready: {status.Message} list_settings reading has what fits this PC. Use app_action {AppTools.DownloadModel} for it.",
            "gsv" when AppHost.GptSovitsStatus(s) is { Ok: false } status => $"GPT-SoVITS is not ready: {status.Message} It needs gsv_folder, voice_sample_path and voice_sample_text.",
            "remote" when AppHost.RemoteStatus(s) is { Ok: false } status => $"The voice server is not ready: {status.Message} The user enters its address and key in Settings → Reading aloud.",
            _ => null
        };
    }

    public static (bool Ok, string Message) AudioCppStatus(AppSettings s)
    {
        using var server = new AudioCppSpeechServer();
        server.Configure(AppHost.CreateAudioSettings(s));
        return server.Status();
    }

    private static IEnumerable<SettingChoice> Speakers(AppSettings s) => (AudioCppCatalog.Voice(s.AudiocppModel)?.Speakers ?? [])
        .Select(v => new SettingChoice(v.Id, $"{v.Name}, {(v.IsFemale ? "female" : "male")}, {v.Language}"));

    // Kinds of settings

    private static AppSetting Switch(string key, string group, string description, string property, Func<AppSettings, bool> read, Action<AppSettings, bool> write) => new(key, group, description)
    {
        Properties = [property], Read = d => Bool(read(d.Values)), Write = (d, v) => ParseBool(v, on => write(d.Values, on)), Choices = Booleans
    };

    private static AppSetting Text(string key, string group, string description, string property, Func<AppSettings, string> read, Action<AppSettings, string> write, Func<IEnumerable<SettingChoice>> choices) => new(key, group, description)
    {
        Properties = [property], Read = d => read(d.Values), Write = (d, v) => Choose(v, choices(), value => write(d.Values, value)), Choices = choices
    };

    private static AppSetting Number(string key, string group, string description, string property, int lowest, int highest, Func<AppSettings, int> read, Action<AppSettings, int> write) =>
        new(key, group, $"{description} A whole number from {lowest} to {highest}.")
        {
            Properties = [property], Read = d => read(d.Values).ToString(CultureInfo.InvariantCulture),
            Write = (d, v) =>
            {
                if (!int.TryParse(v, NumberStyles.AllowLeadingSign | NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite, CultureInfo.InvariantCulture, out var number) || number < lowest || number > highest)
                    return $"It has to be a whole number from {lowest} to {highest}.";
                write(d.Values, number);
                return null;
            }
        };

    /// <summary>A model or level for side chats. The agent's own list says later whether it fits.</summary>
    private static AppSetting Any(string key, string description, string property, Func<AppSettings, string> read, Action<AppSettings, string> write, Action apply) =>
        new(key, AppTools.ChatGroup, description + " \"\" leaves it to the app. Applies to the next one.")
        {
            Properties = [property], Read = d => read(d.Values), Write = (d, v) => { write(d.Values, v.Trim()); return null; }, Apply = apply
        };

    private AppSetting Hotkey(string key, string description, string name, string property, Func<AppSettings, string> read, Action<AppSettings, string> write) =>
        new(key, AppTools.Shortcuts, description + " A key such as \"Right Alt\", \"F8\" or \"Ctrl+Shift+Space\", which works in every app. \"\" means none.")
        {
            Properties = [property], ConfirmRule = "always", Apply = _host.ApplyHotkeys, Read = d => read(d.Values),
            Write = (d, v) =>
            {
                v = v.Trim();
                if (v.Length > 0 && !_host.Platform.Hotkeys.IsValidKey(v)) return $"Skyreach does not know the key \"{v}\".";
                write(d.Values, v);
                return null;
            },
            Confirm = (before, after) => (read(before.Values), read(after.Values)) is var (old, now) && old == now ? null
                : read(after.Values).Length == 0 ? $"Removes the shortcut of “{name}”, now {read(before.Values)}."
                : $"Changes the shortcut of “{name}” from {(read(before.Values) is { Length: > 0 } was ? was : "none")} to {read(after.Values)}. Other apps may stop getting this key."
        };

    /// <summary>The one model and level of an agent.</summary>
    private static IEnumerable<AppSetting> AgentModel(ChatProvider provider, Action apply)
    {
        ModelChoice Saved(SettingsDraft d) => provider.SavedModel!(d.Values) ?? new();
        string[] names = provider.App switch
        {
            "codex" => [nameof(AppSettings.CodexModel), nameof(AppSettings.CodexEffort)],
            "claude" => [nameof(AppSettings.ClaudeModel), nameof(AppSettings.ClaudeEffort)],
            _ => [nameof(AppSettings.AntigravityModel), nameof(AppSettings.AntigravityEffort)]
        };
        const string both = "It counts for the main chat when this agent runs it, and for the tasks given to it.";
        const string from = "\"\" leaves it to the agent. Applies to the next message and the next task.";
        yield return new(ModelKey(provider), AppTools.ChatGroup, $"The model of {provider.Name}. {both} {from} A tier follows new versions.")
        {
            Properties = [names[0]], Read = d => Saved(d).Model, Write = (d, v) => { provider.SaveModel!(d.Values, Saved(d) with { Model = v.Trim() }); return null; }, Apply = apply
        };
        yield return new(EffortKey(provider), AppTools.ChatGroup, $"The thinking level of {provider.Name}. {both} {from}")
        {
            Properties = [names[1]], Read = d => Saved(d).Effort, Write = (d, v) => { provider.SaveModel!(d.Values, Saved(d) with { Effort = v.Trim() }); return null; }, Apply = apply
        };
    }

    private static string? WriteSpeaker(SettingsDraft draft, string value)
    {
        value = value.Trim();
        for (var i = 0; i < KokoroSpeaker.All.Count; i++)
            if (KokoroSpeaker.All[i] is var speaker && new[] { speaker.Code, speaker.Name, speaker.ChineseName }.Contains(value, StringComparer.OrdinalIgnoreCase))
            {
                draft.Values.KokoroSpeaker = i;
                return null;
            }
        return "There is no such voice. list_settings reading has them all.";
    }

    private static IEnumerable<SettingChoice> Booleans() => [new("true"), new("false")];
    private static string Bool(bool value) => value ? "true" : "false";
    private static string? ParseBool(string value, Action<bool> write)
    {
        switch (value.Trim().ToLowerInvariant())
        {
            case "true" or "on" or "yes": write(true); return null;
            case "false" or "off" or "no": write(false); return null;
            default: return "It has to be true or false.";
        }
    }

    private static string? Choose(string value, IEnumerable<SettingChoice> choices, Action<string> write)
    {
        var all = choices.ToList();
        value = value.Trim();
        var choice = all.FirstOrDefault(c => c.Value.Equals(value, StringComparison.OrdinalIgnoreCase)) ?? all.FirstOrDefault(c => value.Length > 0 && value.Equals(c.Name, StringComparison.OrdinalIgnoreCase));
        if (choice == null) return "It is not one of the choices that list_settings shows.";
        write(choice.Value);
        return null;
    }

    private static IReadOnlyList<PetInfo> Pets() => PetCatalog.Available();
    private static bool SameFolder(string first, string second) => string.Equals(Path.GetFullPath(first), Path.GetFullPath(second), StringComparison.OrdinalIgnoreCase);
}
