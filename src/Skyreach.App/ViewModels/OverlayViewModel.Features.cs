using Avalonia.Threading;
using Skyreach.Core.Chat;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>
/// What only some providers can do. Each part of the overlay is there when the main chat implements the interface behind it,
/// whichever provider that is.
/// </summary>
public sealed partial class OverlayViewModel
{
    /// <summary>Only the look of the conversation, which follows the provider's own app.</summary>
    public bool IsCodex => _host.Chat.ProviderId == CodexAppServerBackend.Id;
    /// <summary>The agent can watch a window between messages when the user asks for it.</summary>
    public bool CanWatch => _host.Chat is IProactiveChat;
    /// <summary>The agent takes the pictures through a tool. Without it, they would be taken for nothing.</summary>
    public bool HasAutoScreenshots => _host.Chat is IToolChat;

    /// <summary>The agent that runs the main chat, for the texts that name it.</summary>
    public string AgentName => _host.ChatName;

    /// <summary>A message, a reply or a recording is under way, and would be lost with the chat it belongs to.</summary>
    private bool ChatIsBusy => IsReplyPending || _stopping || _awaitingSend || FollowUp != null || _afterReply.Count > 0 || _freeTurns.Count > 0
        || _sendingReport != null || HasRecording || IsDictating || _moving;

    /// <summary>Another agent runs the main chat. The old chat was closed before.</summary>
    private void OnChatChanged()
    {
        StopWatching();
        IsConnected = false;
        _compacting = _askedAgain = false;
        ConnectionStatus = "";
        WireChat(_host.Chat);
        KeepForSwitch();
        foreach (var name in new[] { nameof(IsCodex), nameof(CanWatch), nameof(HasAutoScreenshots), nameof(HasModelPicker),
            nameof(AgentName), nameof(AgentModelLabel), nameof(AutoScreenshotsTip), nameof(ComposerHint), nameof(FreeMicTip), nameof(ChatUsage), nameof(ShowChatUsage) }) OnPropertyChanged(name);
        ShowMainAgent();
        ShowReadAloud();
        if (!HasStarted) return;
        _host.Chat.Start();
        // One agent hears the recording itself, and another one needs a speech model for it.
        if (FreeMicOn && MissingSpeechModel) StopFreeMic("Download the speech model in Settings, Recording first");
        else if (!FreeMicOn) StartSavedFreeMic();
        if (!StatusIsError) SetStatus(T($"Connecting to {_host.ChatName}…"));
    }

    private void WireFeatures(ILocalChatBackend chat)
    {
        void Post(Action action) => PostFrom(chat, action);
        if (chat is IAudioChat audio)
            audio.VoicePromptUpdated += (session, prompt) => Post(() =>
            {
                if (session == Session?.Id && IsReplyPending && !_stopping && !_ignored && _typedWithAudio != null)
                {
                    Prompt = prompt;
                    _turnCloudSpoken = StripTypedSuffix(prompt, _typedWithAudio);
                    TryLearnHotwords();
                }
            });
        if (chat is IEarlySpeechChat speech)
            speech.SpeechLineReady += (line, answer) =>
            {
                var separate = speech.SeparatesEarlyMessages;
                Post(() => OnSpeechLine(line, answer, separate));
            };
        if (chat is IInterimReplyChat interim) interim.InterimReply += message => Post(() => OnInterimReply(message));
        if (chat is ISteeringChat steering) steering.AnswerRestarted += () => Post(NextReply);
        if (chat is ICodexVoiceChat voice)
            voice.NativeReplyReady += reply => Post(() =>
            {
                if (!_readCodexReply || _stopping || _host.PlayingBackend != "codex") return;
                // Keep Stop available while Codex is fetching the audio.
                if (_host.Voice.ReadCodexReply(reply)) return;
                ReadingProgress = 0;
                IsReading = true;
            });
        if (chat is IRecoveringChat recovering)
            recovering.ReplyRecovered += (session, state, question) => Post(() => OnReplyRecovered(session, state, question));
        if (chat is IProactiveChat proactive)
        {
            UpdateProactiveState();
            proactive.ProactiveState = () => _proactiveState;
            proactive.ProactiveRequested += (tool, text) => Post(() => OnProactiveRequested(tool, text));
        }
        if (chat is IToolChat tools) WireTools(chat, tools);
    }

    private void WireTools(ILocalChatBackend chat, IToolChat tools)
    {
        void Post(Action action) => PostFrom(chat, action);
        tools.Snapshots = Snapshots;
        tools.App = Control;
        tools.History = Past;
        tools.UtteranceIgnored += () => Post(OnUtteranceIgnored);
        tools.Progress += text => Post(() =>
        {
            if (_stopping || _ignored || !IsReplyPending) return;
            ReplyActivity = text;
        });
        tools.Operating += title => Post(() =>
        {
            if (!_stopping && !_ignored && IsReplyPending) ReplyActivity = T("Controlling {0}…", Shorten(title));
        });
        tools.Notice += text => Post(() =>
        {
            if (!_stopping && IsReplyPending) ChatNotice = T(text);
        });
    }

    private void OnSpeechLine(string line, bool answer, bool separate)
    {
        // A local voice gets the answer through LocalVoiceUpdated, but not the messages before it.
        if (_readLocalReply && separate && !_stopping && !_ignored && !answer) _host.Voice.ReadEarlyMessage(line);
        if (!_readCodexReply || _stopping || _host.PlayingBackend != "codex") return;
        // The Codex voice reads one growing text, so more than one early message would hold up the answer.
        if (!answer && _readEarly) return;
        _readEarly = true;
        if (!_host.Voice.ReadCodexLine(line, answer) || IsReading) return;
        ReadingProgress = 0;
        IsReading = true;
    }
}
