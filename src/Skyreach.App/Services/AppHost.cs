using Skyreach.Core;
using Skyreach.Core.Chat;
using Skyreach.Core.Configuration;
using Skyreach.Core.Guide;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Localization;
using Skyreach.Core.Platform;
using Skyreach.Core.Voice;

namespace Skyreach.App.Services;

/// <summary>
/// The app's long-lived services. Everything platform-specific comes in through
/// <see cref="PlatformServices"/>, so a macOS or Linux head only needs its own implementation.
/// </summary>
public sealed class AppHost : IAsyncDisposable
{
    public AppHost(PlatformServices platform, SettingsStore store)
        : this(platform, store, ChatProviders.Find(store.Settings.DefaultProvider, store.Settings.CodexAccount) ?? ChatProviders.Default) { }

    internal AppHost(PlatformServices platform, SettingsStore store, ChatProvider provider)
    {
        Platform = platform;
        Store = store;
        _provider = provider;
        Workspace = provider.CreateWorkspace(store);
        Guide = new UserGuide(store);
        SpeechModelFiles = new SpeechModelService(this);
        Updates = new AppUpdates(() => Settings.MirrorCdk);
        Guide.Changed += deliver =>
        {
            if (deliver) RefreshChatSettings();
            else _undelivered = true;
        };
        Localizer.Instance.SetLanguage(Settings.Language);
        Agents = new AgentTasks();
        Limits = new UsageLimits((app, token) => Agents.CodexLimitsAsync(app, token));
        Agents.UsageLimits = Limits;
        Chat = CreateChat();
        RefreshChatSettings();
        Voice = new LocalVoice(null, platform.Audio);
        ApplyVoiceSettings();
        ApplySpeechSettings();
        Dictation = new LocalDictation(platform.Microphone, _speechRecognizer);
        FreeMic = new FreeMic(platform.Microphone, platform.Audio, _speechRecognizer.Transcribe, platform.SpeechDetector) { MinLevel = () => Settings.FreeMicMinLevel };
    }

    private ChatProvider _provider;
    private readonly List<Task> _retired = [];
    private readonly LocalSpeechRecognizer _speechRecognizer = new();

    /// <summary>Recordings go to the agent as they are. Otherwise Skyreach transcribes them and sends text.</summary>
    public bool UsesDirectAudio => Settings.SttBackend == "codex" && Chat is IAudioChat;

    /// <summary>Hold-to-talk microphone capture.</summary>
    public LocalDictation Dictation { get; }

    public FreeMic FreeMic { get; }
    public SpeechModelDownload DetectorDownload { get; } = new();
    public bool HasSpeechDetector => Platform.SpeechDetector != null || SpeechModels.IsInstalled(SpeechModels.Silero);
    public void DownloadSpeechDetector() => DetectorDownload.Start(SpeechModels.Silero, SpeechModelSource.GitHub);

    public FreeMicOptions FreeMicOptions()
    {
        var local = !UsesDirectAudio;
        var check = !local && SpeechModels.IsInstalled(SpeechModels.Get(Settings.SttModel));
        return new(Settings.SttInputDevice, local ? Settings.SttModel : null, check ? Settings.SttModel : null, Settings.FreeMicHeadphones);
    }

    internal Task<string?> CaptionAsync(VoiceCaption caption, CancellationToken cancel)
    {
        var model = Settings.SttModel;
        return Task.Run(() => caption.Transcribe(_speechRecognizer, model, cancel));
    }

    /// <summary>The download source: the chosen one, or ModelScope for Chinese and Hugging Face otherwise.</summary>
    public string SpeechDownloadSource => Settings.SttDownloadSource.Length > 0
        ? Settings.SttDownloadSource
        : SpeechModelSource.Default(Localizer.Instance.Language);

    /// <summary>The model download in progress, kept here so it continues when Settings closes.</summary>
    public SpeechModelDownload SpeechDownload { get; } = new();
    public SpeechModelDownload KokoroDownload { get; } = new();
    // Two, because both are needed and both are large.
    public SpeechModelDownload AudioCppDownload { get; } = new();
    public SpeechModelDownload AudioCppVoiceDownload { get; } = new();
    public SpeechModelDownload AudioCppAlignerDownload { get; } = new();
    public SpeechModelService SpeechModelFiles { get; }
    public AppUpdates Updates { get; }

    /// <summary>Apply beam-search and hotwords settings to the local speech recognizer.</summary>
    public void ApplySpeechSettings()
    {
        _speechRecognizer.UseBeamSearch = Settings.SttBeamSearch;
        _speechRecognizer.HotwordsFile = Settings.SttBeamSearch ? SpeechHotwords.EnsureDefaultFile() : null;
    }

    /// <summary>Learn missing hotwords and recurring misrecognitions from local-vs-cloud transcripts in the background.</summary>
    public void LearnHotwords(string localSpoken, string cloudSpoken)
    {
        if (!Settings.SttBeamSearch || string.IsNullOrWhiteSpace(localSpoken) || string.IsNullOrWhiteSpace(cloudSpoken))
            return;
        _ = Task.Run(() =>
        {
            try { SpeechHotwordLearner.Learn(localSpoken, cloudSpoken); }
            catch (Exception error) { Log.Warning($"Hotword learning skipped: {error.Message}"); }
        });
    }

    /// <summary>Load the speech model in the background so the first dictation is quick.</summary>
    public void PreloadSpeech()
    {
        ApplySpeechSettings();
        if (!UsesDirectAudio) Dictation.Preload(Settings.SttModel);
    }

    public PlatformServices Platform { get; }
    public SettingsStore Store { get; }
    public IChatWorkspace Workspace { get; private set; }
    /// <summary>The user's AGENTS.md, which all agents of the main chat share.</summary>
    public UserGuide Guide { get; }
    // What the chat itself noted is already in the conversation. New instructions would make the agent read all of it again without its cache,
    // so they wait for a new chat or a long pause, after which the cache is gone anyway.
    private bool _undelivered;
    private DateTime _lastMessage = DateTime.UtcNow;

    /// <summary>A message is about to be sent. The user may have edited the file since the last one.</summary>
    public void PrepareMessage()
    {
        Guide.Reload();
        if (_undelivered && DateTime.UtcNow - _lastMessage > (Chat is ICompactingChat chat ? chat.CacheLasts : CacheLife.Codex)) RefreshChatSettings();
        _lastMessage = DateTime.UtcNow;
    }

    private readonly CancellationTokenSource _review = new();
    private Task _reviewing = Task.CompletedTask;

    /// <summary>
    /// Go through the user's new messages once if that has not been done today. Skyreach asks for this only when it starts. Nothing repeats it later.
    /// </summary>
    /// <param name="said">What the user said in the open chat, for the very first time.</param>
    public Task ReviewGuideAsync(IReadOnlyList<string> said) => _reviewing.IsCompleted && Guide.ReviewIsDue && Chat is IReviewingChat chat
        ? _reviewing = ReviewAsync(chat, said) : _reviewing;

    private async Task ReviewAsync(IReviewingChat chat, IReadOnlyList<string> said)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_review.Token);
        limit.CancelAfter(TimeSpan.FromMinutes(4));
        try
        {
            await using var model = chat.CreatePrivateModel(Workspace.Folder);
            await Guide.ReviewAsync(model, said, limit.Token);
        }
        catch (Exception error) { Log.Warning($"The review of the notes ended early ({error.GetType().Name})."); }
    }

    public AppSettings Settings => Store.Settings;
    /// <summary>Skyreach's main chat. What it can do beyond that is told by the interfaces in ChatFeatures.cs.</summary>
    public ILocalChatBackend Chat { get; private set; }
    public string ChatName => Chat.DisplayName(Chat.ProviderId);
    public ChatProvider Provider => _provider;
    /// <summary>The main chat that is open now, or was last.</summary>
    public string SavedChat => _provider.SavedChat(Settings);
    /// <summary>Tasks that Skyreach's chat gave to other chats. They go on when the setting is turned off.</summary>
    public AgentTasks Agents { get; internal set; }
    public UsageLimits Limits { get; internal set; }
    public GlobalResets GlobalResets { get; internal set; } = new();
    /// <summary>The main chat reached its provider. Settings show it as well.</summary>
    public bool IsConnected { get; private set; }
    /// <summary>Comes from any thread.</summary>
    public event Action? ConnectionChanged;
    /// <summary>Closing Skyreach now would cut off work that an agent does in a process of Skyreach.</summary>
    public bool OwnsRunningTask => Agents.OwnsRunningTask || Chat.OwnsRunningTask;
    /// <summary>Started with --dev: save what each proactive check saw and answered, with its screenshot, beside the logs.</summary>
    public bool DeveloperMode { get; internal set; } = Environment.GetCommandLineArgs().Contains("--dev");
    private bool _closing;

    /// <summary>The next start reopens the chat that is open when Skyreach closes.</summary>
    private ILocalChatBackend CreateChat()
    {
        var provider = _provider;
        var chat = provider.CreateChat(Store);
        chat.ConnectionChanged += connected =>
        {
            // One that was replaced may still have something to say.
            if (provider != _provider) return;
            IsConnected = connected;
            ConnectionChanged?.Invoke();
        };
        chat.ChatOpened += id => { if (provider.SavedChat(Settings) != id) Store.Update(s => provider.SaveChat(s, id)); };
        return chat;
    }

    /// <summary>Whether something would be lost if the main chat were replaced now. The overlay knows.</summary>
    internal Func<bool>? ChatIsBusy { get; set; }
    /// <summary>The chat that an agent opens when it takes over, by its ID. "" is a new one, and null the one that it had last. The overlay knows.</summary>
    internal Func<ChatProvider, string?>? ChatToOpen { get; set; }
    /// <summary>The main chat is about to be replaced, and is still there.</summary>
    public event Action? ChatChanging;
    /// <summary>Another agent runs the main chat from now on.</summary>
    public event Action? ChatChanged;

    /// <summary>
    /// Let another agent run the main chat. It goes on with the conversation on the screen, in a session of its own and with its
    /// own model. Tasks in other chats go on, and the new one gets their results. False while a reply or a message is under way: nothing changed then.
    /// </summary>
    public bool SwitchProvider(ChatProvider provider)
    {
        if (provider == _provider) return true;
        if (_closing || Chat.OwnsRunningTask || ChatIsBusy?.Invoke() == true) return false;
        Log.Info($"The main chat changes from {_provider.Id} to {provider.Id}");
        ChatChanging?.Invoke();
        var old = Chat;
        _provider = provider;
        Store.Update(s =>
        {
            s.DefaultProvider = provider.StorageId;
            if (provider.StorageId == CodexAppServerBackend.Id) s.CodexAccount = provider.AccountId;
        });
        if (ChatToOpen?.Invoke(provider) is { } open) Store.Update(s => provider.SaveChat(s, open));
        Workspace = provider.CreateWorkspace(Store);
        IsConnected = false;
        Chat = CreateChat();
        RefreshChatSettings();
        ApplyVoiceSettings();
        _retired.RemoveAll(t => t.IsCompleted);
        _retired.Add(Task.Run(async () =>
        {
            try { await old.DisposeAsync(); }
            catch (Exception error) { Log.Warning($"Could not close the former main chat ({error.GetType().Name})."); }
        }));
        ChatChanged?.Invoke();
        ConnectionChanged?.Invoke();
        if (UsesLocalVoice) Voice.Preload();
        PreloadSpeech();
        return true;
    }

    /// <summary>What the user chose for the agent of the main chat. Its tasks in other chats use the same.</summary>
    public ModelChoice ChatModel => _provider.SavedModel?.Invoke(Settings) ?? new();
    public void ChooseChatModel(ModelChoice choice)
    {
        if (Chat is IModelChoiceChat) ChooseModel(_provider, choice);
    }
    public void ChooseModel(ChatProvider provider, ModelChoice choice)
    {
        if (provider.SaveModel is not { } save) return;
        Store.Update(s => save(s, choice));
        ApplyModels();
    }

    /// <summary>For the next message and the next task.</summary>
    public void ApplyModels()
    {
        if (Chat is IModelChoiceChat chat) chat.Choose(_provider.SavedModel?.Invoke(Settings));
        foreach (var provider in ChatProviders.All) Agents.Choose(provider.App, provider.SavedModel?.Invoke(Settings) ?? new());
        Agents.SideApp = Settings.SideChatApp;
        Agents.Choose(AgentTasks.SideChats, new(Settings.SideChatModel, Settings.SideChatEffort));
    }

    /// <summary>The user turned learning on or off.</summary>
    public void ApplyLearning()
    {
        if (!Settings.LearnPreferences) Guide.ForgetMessages();
        RefreshChatSettings();
    }

    public void RefreshChatSettings()
    {
        ApplyModels();
        if (Chat is ICompactingChat compacting) compacting.CompactAt = Settings.CompactChatAt;
        Chat.OpeningPrompt = Guide.Compose();
        _undelivered = false;
        Agents.Desktop = Settings.PcControl && Settings.AgentTasks ? Platform.Control : null;
        Agents.ChatApp = _provider.App;
        Agents.PreferQuota = Settings.PreferQuota;
        Agents.ConfirmationMode = Settings.TaskConfirmation;
        Agents.CountdownSeconds = Settings.TaskCountdownSeconds;
        if (Chat is IToolChat tools)
        {
            tools.Desktop = Settings.PcControl ? Platform.Control : null;
            tools.Agents = Settings.AgentTasks ? Agents : null;
            Agents.Allow(Settings.AgentTasks);
        }
        try
        {
            Workspace.WritePointer();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Only a chat that the user opens there without Skyreach needs it.
            Log.Warning($"Could not write the instruction file of the {ChatName} project ({error.Message}).");
        }
    }

    public event Action? Closing;

    public LocalVoice Voice { get; }

    private ISpeechSynthesizer? _reader;
    /// <summary>
    /// The voice in use. Codex Read Aloud can only read what Codex wrote, so with another agent a Windows voice stands in for it.
    /// The saved choice stays.
    /// </summary>
    public string PlayingBackend
    {
        get
        {
            var hasWindowsVoices = Platform.SystemVoices.Count > 0;
            var chosen = Settings.EffectivePlayingBackend(hasWindowsVoices);
            return chosen != "codex" || Chat is ICodexVoiceChat ? chosen : hasWindowsVoices ? "windows" : "none";
        }
    }
    public ISystemVoice? WindowsVoice => Platform.SystemVoices.FirstOrDefault(v => v.Id == Settings.WindowsVoiceId)
        ?? Platform.SystemVoices.FirstOrDefault();

    public bool UsesLocalVoice => PlayingBackend switch
    {
        "windows" => WindowsVoice != null,
        "sherpa" => SpeechModels.IsInstalled(KokoroSpeech.Model),
        "remote" => RemoteStatus(Settings).Ok,
        "gsv" => GptSovitsStatus(Settings).Ok,
        "audiocpp" => CreateAudioSettings(Settings) is { Build: not null, Voice: { } voice } && SpeechModels.IsInstalled(voice.Download),
        _ => false,
    };

    public void ApplyVoiceSettings()
    {
        var previous = _reader;
        _reader = PlayingBackend switch
        {
            "windows" => WindowsVoice,
            "sherpa" => previous as KokoroSpeech ?? new KokoroSpeech(),
            "audiocpp" => previous as AudioCppSpeechServer ?? new AudioCppSpeechServer { ServerStarted = Platform.Desktop.EndWithApp },
            "remote" => previous as RemoteSpeech ?? new RemoteSpeech(),
            "gsv" => previous as GptSovitsSpeechServer ?? new GptSovitsSpeechServer { ServerStarted = Platform.Desktop.EndWithApp },
            _ => null,
        };
        if (_reader is RemoteSpeech remote) remote.Configure(RemoteSpeechSettings.Of(Settings));
        if (_reader is KokoroSpeech kokoro) kokoro.Speaker = Settings.KokoroSpeaker;
        if (_reader is GptSovitsSpeechServer sovits) sovits.Configure(GptSovitsSettings.Of(Settings));
        if (_reader is AudioCppSpeechServer server) server.Configure(CreateAudioSettings(Settings));
        Voice.SetSynthesizer(_reader, PlayingBackend == "codex" ? Platform.CodexReader : null);
        // Releasing a GPU server or an in-flight native model can take a few seconds.
        if (previous != _reader && previous is IDisposable retired) _ = Task.Run(retired.Dispose);
    }

    public static AudioCppSettings CreateAudioSettings(AppSettings settings) => new(AudioCppCatalog.Installed, AudioCppCatalog.Voice(settings.AudiocppModel),
        settings.AudiocppGpu, settings.AudiocppSpeaker, settings.VoiceSamplePath, settings.VoiceSampleText.Trim(), settings.AudiocppSeed, AudioCppCatalog.Installed is { Backend: not "cpu" } && SpeechModels.IsInstalled(AudioCppCatalog.Aligner));

    public static (bool Ok, string Message) GptSovitsStatus(AppSettings settings)
    {
        using var server = new GptSovitsSpeechServer();
        server.Configure(GptSovitsSettings.Of(settings));
        return server.Status();
    }

    public static (bool Ok, string Message) RemoteStatus(AppSettings settings)
    {
        using var remote = new RemoteSpeech();
        remote.Configure(RemoteSpeechSettings.Of(settings));
        return remote.Status();
    }

    /// <summary>End the audio.cpp server, also one that is loading or reading, so that its files can be deleted. <see cref="ApplyReader"/> brings the voice back.</summary>
    public async Task StopAudioCppAsync()
    {
        if (_reader is not AudioCppSpeechServer server) return;
        Voice.SetSynthesizer(null);
        await server.StopAsync();
    }

    /// <summary>Apply settings that services read once: agent, voice and shortcuts. This stops a reading.</summary>
    public void ApplySettings()
    {
        ApplyLanguage();
        ApplyReader();
        ApplyHotkeys();
        PreloadSpeech();
    }

    // The parts, for a change that must not disturb anything else.
    public void ApplyLanguage()
    {
        Localizer.Instance.SetLanguage(Settings.Language);
        RefreshChatSettings();
    }

    public void ApplyReader()
    {
        ApplyVoiceSettings();
        if (UsesLocalVoice) Voice.Preload();
    }

    public void ApplyHotkeys() => Platform.Hotkeys.SetBindings(HotkeyBindings());

    public IReadOnlyDictionary<HotkeyAction, string> HotkeyBindings() => new Dictionary<HotkeyAction, string>
    {
        [HotkeyAction.HoldToTalk] = Settings.HotkeyTalk,
        [HotkeyAction.ToggleFreeMic] = Settings.HotkeyFreeMic,
    };

    public async ValueTask DisposeAsync()
    {
        _closing = true;
        Closing?.Invoke();
        Platform.Hotkeys.Stop();
        Voice.Dispose();
        (Platform.CodexReader as IDisposable)?.Dispose();
        SpeechDownload.Cancel();
        KokoroDownload.Cancel();
        AudioCppDownload.Cancel();
        AudioCppVoiceDownload.Cancel();
        AudioCppAlignerDownload.Cancel();
        (_reader as IDisposable)?.Dispose();
        DetectorDownload.Cancel();
        FreeMic.Dispose();
        Dictation.Stop(cancel: true);
        _speechRecognizer.Dispose();
        Store.SaveNow();
        _review.Cancel();
        await _reviewing;
        await Agents.DisposeAsync();
        await Chat.DisposeAsync();
        await Task.WhenAll(_retired);
    }
}
