using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Skyreach.Core.Chat;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>One agent with its model. One of them runs the main chat.</summary>
public sealed partial class AgentCard(ChatProvider provider, AgentModelPicker picker) : ObservableObject
{
    public ChatProvider Provider => provider;
    public string Name => provider.Name;
    public AgentModelPicker Picker => picker;
    [ObservableProperty] private bool _isMain;
    public string UseLabel => T("Use {0} for the main chat", Name);
    public string Hint => provider == ChatProviders.Antigravity ? T("Only its Gemini models hear recordings.") : "";

    internal void Translate()
    {
        OnPropertyChanged(nameof(UseLabel));
        OnPropertyChanged(nameof(Hint));
        picker.Show();
    }
}

/// <summary>The agents, which of them runs Skyreach's main chat, and what the pages show for it.</summary>
public sealed partial class SettingsViewModel
{
    public IReadOnlyList<AgentCard> Agents { get; }
    /// <summary>Side chats look something up for the main chat.</summary>
    public IReadOnlyList<Choice> SideChatAgents { get; }
    [ObservableProperty] private Choice? _sideChatAgent;
    public AgentModelPicker SideModel { get; }
    private IEnumerable<AgentModelPicker> Pickers => Agents.Select(a => a.Picker).Append(SideModel);

    partial void OnSideChatAgentChanged(Choice? value)
    {
        if (_loading || value is null || value.Value == S.SideChatApp) return;
        // Claude Code (often backed by DeepSeek or custom endpoints) works best with Default ("") so it inherits settings.json directly;
        // Codex defaults to its fast Economy tier.
        var defaultModel = Skyreach.Core.Chat.AgentTasks.IsCodex(value.Value) ? Skyreach.Core.Chat.AgentTasks.DefaultSideModel.Model : "";
        Save(s => (s.SideChatApp, s.SideChatModel, s.SideChatEffort) = (value.Value, defaultModel, ""));
        _host.ApplyModels();
        SideModel.SetApp(value.Value, value.Label);
    }

    /// <summary>Why the last choice was not taken.</summary>
    [ObservableProperty] private string _chatAgentStatus = "";

    /// <summary>For the texts that name the agent.</summary>
    public string AgentName => _host.ChatName;
    /// <summary>It can listen to a recording. Otherwise Skyreach turns speech into text first.</summary>
    public bool AgentTakesAudio => _host.Chat is IAudioChat;
    public bool TranscribesHere => !_host.UsesDirectAudio;
    public bool HasCodexVoice => _host.Chat is ICodexVoiceChat;

    public string ConnectionHelp => _host.Provider == ChatProviders.Antigravity
        ? T("Skyreach works through the Antigravity command line program (agy). Install or update it and sign in with “agy login”, then reconnect.")
        : _host.Provider == ChatProviders.ClaudeCode ? T("Skyreach works through the Claude Code command line. Install or update it and sign in with “claude auth login”, then reconnect.")
        : T("Skyreach works through the Codex CLI, your own or the one in Codex Desktop, whichever is newer. Install or update one of them and sign in, then reconnect.");

    public double LeastCompactAt => ChatLength.Least / 1000d;
    public double MostCompactAt => ChatLength.Most / 1000d;
    public double CompactStep => ChatLength.Step / 1000d;
    /// <summary>In thousands of tokens.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CompactAtText))] private double _compactAt = ChatLength.Default / 1000d;
    public string CompactAtText => T("{0}k tokens", (int)Math.Round(CompactAt));
    partial void OnCompactAtChanged(double value)
    {
        if (_loading) return;
        Save(s => s.CompactChatAt = ChatLength.Fit((int)Math.Round(value) * 1000));
        _host.RefreshChatSettings();
    }

    /// <summary>The conversation goes on with this agent.</summary>
    [RelayCommand]
    private void UseForChat(AgentCard agent) =>
        ChatAgentStatus = _host.SwitchProvider(agent.Provider) ? "" : T("Wait until the reply and your message are finished, then change the agent.");

    private void ShowChatAgent()
    {
        foreach (var agent in Agents) agent.IsMain = agent.Provider == _host.Provider;
    }

    private void OnChatChanged()
    {
        ShowChatAgent();
        ChatAgentStatus = "";
        foreach (var name in new[] { nameof(AgentName), nameof(AgentTakesAudio), nameof(TranscribesHere), nameof(HasCodexVoice), nameof(ConnectionHelp) }) OnPropertyChanged(name);
        ShowReader();
    }
}
