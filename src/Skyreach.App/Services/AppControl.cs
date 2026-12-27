using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia.Threading;
using Skyreach.App.ViewModels;
using Skyreach.Core;
using Skyreach.Core.Chat;
using Skyreach.Core.Configuration;
using Skyreach.Core.Guide;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Localization;
using Skyreach.Core.Voice;

namespace Skyreach.App.Services;

/// <summary>
/// Skyreach's own chat reads and controls Skyreach through this. See <see cref="AppTools"/>. Everything here runs on the UI thread. Nothing opens a
/// dialog: what needs a yes says so in its answer, and the chat asks.
/// </summary>
internal sealed class AppControl : IAppTools
{
    private const int RememberedResults = 6;
    /// <summary>Below the limit of the tool server, so that a slow answer still says that something has started.</summary>
    internal TimeSpan Patience = TimeSpan.FromSeconds(5);

    private readonly AppHost _host;
    private readonly OverlayViewModel _vm;
    internal AppSettingsCatalog Catalog { get; }

    /// <summary>What waits until it disturbs nobody.</summary>
    private sealed record Waiting(string Name, Timing Timing, Func<bool> Run)
    {
        public AppSetting? Setting { get; init; }
        public SettingsDraft? Draft { get; init; }
    }
    private readonly List<Waiting> _waiting = [];
    private sealed record Result(string Name, string Text, DateTime Time);
    private readonly List<Result> _results = [];
    private bool _wasSettled;
    private sealed record Undoable(IReadOnlyList<AppSetting> Settings, SettingsDraft Before);
    private Undoable? _undo;

    private CodexVoiceList? _codexVoices;
    private bool _loadingVoices;
    /// <summary>Replaced in tests, which touch no account.</summary>
    internal Func<string, string?, CancellationToken, Task<CodexVoiceList>> CodexVoices = new CodexAccountVoices().LoadAsync;

    public AppControl(AppHost host, OverlayViewModel vm)
    {
        _host = host;
        _vm = vm;
        Catalog = new(host, vm, () => _codexVoices, voice => _ = LoadCodexVoicesAsync(voice));
    }

    private AppSettings S => _host.Settings;

    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    private static ToolResult Answer(object value, bool error = false) => new(JsonSerializer.Serialize(value, Json), error);
    private static ToolResult Refuse(string status, string message) => Answer(new { status, message }, error: true);

    public Task<ToolResult> CallAsync(string tool, JsonElement args, bool mayChange, CancellationToken token) =>
        Dispatcher.UIThread.InvokeAsync(() => HandleAsync(tool, args, mayChange, token));

    private async Task<ToolResult> HandleAsync(string tool, JsonElement args, bool mayChange, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_vm.IsStopping) return new("The user stopped this.", true);
        switch (tool)
        {
            case AppTools.Status: return Answer(Status());
            case AppTools.List: return await ListAsync(args.Str("group"), token);
        }
        if (!mayChange && !(tool == AppTools.Act && args.Str("action") == AppTools.ListChats))
            return new("This message is a report, not a request from the user, so nothing in Skyreach was changed and nothing was confirmed. Suggest it and let the user decide.", true);
        var confirmed = args.Bool("confirmed");
        return tool switch
        {
            AppTools.Change => await ChangeAsync(args, confirmed, token),
            AppTools.Remember => Remember(args),
            AppTools.Act => await ActAsync(args.Str("action"), args.Prop("arguments"), confirmed, token),
            _ => new("Unknown tool.", true)
        };
    }

    // Reading

    private object Status() => new
    {
        version = Version,
        runs_as_administrator = _host.Platform.Desktop.IsElevated,
        overlay = new { shown = _vm.OverlayShown, auto_hide = S.AutoHide, locked = S.WindowLocked },
        chat = new { agent = _host.ChatName, connected = _host.IsConnected, title = _vm.ConversationTitle, model = _vm.ModelLabel },
        microphone = new { free_mic = _vm.FreeMicOn, listening = _vm.SpeakFreely && _vm.OverlayShown, speech_to_text = _host.UsesDirectAudio ? _host.ChatName : SpeechModels.Get(S.SttModel).Label },
        reading = new { engine = _host.PlayingBackend, reading_now = _vm.IsReading },
        watching_a_window = _vm.Watching,
        open_tasks = _host.Agents.HasOpenTasks,
        active_schedules = _host.Agents.Schedules.All.Count(s => !s.Paused),
        downloads = Downloads().Select(d => new { model = d.ModelKey, percent = Math.Round((d.Progress?.Fraction ?? 0) * 100) }),
        update = new
        {
            state = _host.Updates switch
            {
                { IsInstalling: true } => "installing", { IsBusy: true } => "checking", { Ready: true } => "installed, restart to use it", { Failed: true } => "failed",
                { Update.CanApply: true } => "available", { Update: not null } => "available, but only on the release page", { Checked: true } => "up to date", _ => "not checked"
            },
            version = _host.Updates.Update?.Version, details = _host.Updates.Status
        },
        waits_for_the_end_of_the_reply = _waiting.Select(w => w.Name),
        recently_ended = _results.Select(r => new { action = r.Name, result = r.Text, minutes_ago = (int)(DateTime.UtcNow - r.Time).TotalMinutes })
    };

    private IEnumerable<SpeechModelDownload> Downloads() => new[] { _host.SpeechDownload, _host.KokoroDownload, _host.AudioCppDownload, _host.AudioCppVoiceDownload, _host.DetectorDownload }.Where(d => d.IsRunning);

    private async Task<ToolResult> ListAsync(string group, CancellationToken token)
    {
        if (group.Length > 0 && !AppTools.Groups.Contains(group)) return Refuse("invalid", $"The groups are {string.Join(", ", AppTools.Groups)}.");
        bool Wants(string name) => group.Length == 0 || group == name;
        if (Wants(AppTools.Reading)) await _host.SpeechModelFiles.FindFitAsync();
        var now = Current();
        // Reading them can start each agent once, so only when the chat settings are what this is about.
        var models = group == AppTools.ChatGroup ? await ModelChoicesAsync(token) : [];
        return Answer(new
        {
            settings = Catalog.All.Where(s => Wants(s.Group)).Select(s => new
            {
                setting = s.Key, value = s.Read(now), waits_to_become = _waiting.FirstOrDefault(w => w.Setting == s)?.Draft is { } draft ? s.Read(draft) : null,
                description = s.Description, needs_confirmation = s.ConfirmRule,
                choices = (s.Choices?.Invoke().Select(c => c.Name is { Length: > 0 } name && name != c.Value ? new { value = c.Value, name } : (object)c.Value) ?? models.GetValueOrDefault(s.Key))?.ToList() is { Count: > 0 } choices ? choices : null
            }),
            speech_models = Wants(AppTools.Recording) || Wants(AppTools.Reading) ? _host.SpeechModelFiles.All.Where(m => Wants(SpeechModelService.Reads(m) ? AppTools.Reading : AppTools.Recording)).Select(m => new
            {
                model = m.Key, name = m.Label, use = SpeechModelService.Reads(m) ? "reading" : "speech recognition", languages = m.Languages.Length > 0 ? m.Languages : null, size = m.SizeLabel,
                installed = SpeechModels.IsInstalled(m), downloading = _host.SpeechModelFiles.IsDownloading(m) ? true : (bool?)null,
                note = AudioCppCatalog.Voice(m.Key)?.Note, selected = _host.SpeechModelFiles.IsSelected(m)
            }) : null,
            user_guide = Wants(AppTools.ChatGroup) ? new { file = _host.Guide.Path, notes = Notes() } : null,
            audiocpp = Wants(AppTools.Reading) ? AudioCpp() : null,
            gpt_sovits = Wants(AppTools.Reading) ? AppHost.GptSovitsStatus(S) is var (sovitsReady, sovitsStatus) ? new { ready = sovitsReady, status = sovitsStatus } : null : null,
            voice_server = Wants(AppTools.Reading) ? AppHost.RemoteStatus(S) is var (ready, status) ? new { ready, status, key = S.RemoteTtsKey.Length > 0 ? "set" : "not set" } : null : null,
            mirror_cdk = Wants(AppTools.General) ? S.MirrorCdk.Length > 0 ? "set" : "not set" : null
        });
    }

    private object AudioCpp()
    {
        var (ready, message) = AppSettingsCatalog.AudioCppStatus(S);
        var fit = _host.SpeechModelFiles.Fit!;
        return new
        {
            ready, status = message, graphics_cards = fit.Cards, recommended_version = fit.Build.Download.Key, version_for = fit.Build.Label,
            installed_version = AudioCppCatalog.Installed?.Download.Key, recommended_voice = fit.Suggested.Key,
            hint = fit.OldDriver ? "The NVIDIA driver is too old for a faster version. The user can update it." : null
        };
    }

    private IEnumerable<object> Notes() => _host.Guide.Notes.Select(n => new { section = GuideDocument.Id(n.Section), note = n.Text });

    private ToolResult Remember(JsonElement args)
    {
        var action = args.Str("action");
        var problem = _host.Guide.FromAgent(action, args.Str("section"), args.Str("text"), args.Str("note"));
        Log.Info($"The chat changes its notes action={(problem == null ? action : "refused")}");
        return Answer(new { status = problem == null ? "applied" : "invalid", message = problem, notes = Notes() }, error: problem != null);
    }

    private async Task<AgentModels?> ModelsAsync(string app, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(Patience);
        try { return await Task.Run(() => _host.Agents.ModelsAsync(app, false, limit.Token), limit.Token); }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            Log.Warning($"Could not read the models of {app} ({error.GetType().Name}).");
            return null;
        }
    }

    private async Task<Dictionary<string, IEnumerable<object>>> ModelChoicesAsync(CancellationToken token)
    {
        var settings = Catalog.All.Select(s => (s.Key, Model: AppSettingsCatalog.ModelOf(s.Key, S.SideChatApp))).Where(s => s.Model != null).ToList();
        var apps = settings.Select(s => s.Model!.Value.App).Distinct().ToList();
        var lists = apps.Zip(await Task.WhenAll(apps.Select(a => ModelsAsync(a, token)))).ToDictionary(p => p.First, p => p.Second);
        var choices = new Dictionary<string, IEnumerable<object>>();
        foreach (var (key, model) in settings)
            choices[key] = lists[model!.Value.App] is not { } list ? ["This list could not be read now."]
                : key == model.Value.Model ? ModelNames(list) : ["", .. Levels(list, Catalog.Find(model.Value.Model)!.Read(Current()))];
        return choices;
    }

    private static IEnumerable<object> ModelNames(AgentModels list) =>
        [.. AgentModels.TierNames.Where(list.Tiers.ContainsKey).Select(t => (object)new { value = AgentModels.OfTier(t), name = $"newest {t} model, now {list.Tiers[t].Name}", levels = list.Tiers[t].Efforts }),
            .. list.Models.Select(m => new { value = m.Id, name = m.Name, levels = m.Efforts })];
    private static IReadOnlyList<string> Levels(AgentModels list, string model) => list.Efforts(model) ?? [];

    // Changing settings

    /// <summary>What the settings are, or will be once everything that waits has run.</summary>
    private SettingsDraft Current(bool withWaiting = false)
    {
        var copy = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(S, SettingsStore.JsonOptions), SettingsStore.JsonOptions)!;
        var draft = new SettingsDraft(copy) { StartWithWindows = _host.Platform.Desktop.StartWithSystem, CodexVoice = _codexVoices?.Selected ?? "" };
        if (withWaiting)
            foreach (var waiting in _waiting) waiting.Setting?.Copy(waiting.Draft!, draft);
        return draft;
    }

    private async Task<ToolResult> ChangeAsync(JsonElement args, bool confirmed, CancellationToken token)
    {
        var asked = args.Items("changes").Select(c => (Key: c.Str("setting").Trim(), Value: c.Prop("value"))).ToList();
        if (asked.Count == 0) return Refuse("invalid", "Name at least one setting with its new value.");
        // Models first, or the list of the old agent and model would decide about a level.
        var before = Current(withWaiting: true);
        var after = Current(withWaiting: true);
        var problems = new List<object>();
        var settings = new List<AppSetting>();
        foreach (var (key, value) in asked.OrderBy(a => a.Key == AppSettingsCatalog.ChatAgent ? 0 : 1))
        {
            var text = value.ValueKind switch
            {
                JsonValueKind.String => value.GetString()!, JsonValueKind.True => "true", JsonValueKind.False => "false", JsonValueKind.Number => value.GetRawText(), _ => null
            };
            var setting = Catalog.Find(key);
            var problem = setting == null ? "There is no such setting. list_settings has them all."
                : settings.Contains(setting) ? "It is named twice."
                : text == null ? "The value is missing." : setting.Write(after, text);
            if (problem != null) problems.Add(new { setting = key, problem });
            else settings.Add(setting!);
        }
        if (problems.Count == 0 && await CheckModelsAsync(settings, after, token) is { } model) problems.Add(new { problem = model });
        if (problems.Count == 0 && Catalog.Check(after, settings.Select(s => s.Key).ToHashSet()) is { } together) problems.Add(new { problem = together });
        if (problems.Count > 0) return Answer(new { status = "invalid", message = "Nothing was changed.", problems }, error: true);
        return Commit(settings, before, after, confirmed);
    }

    /// <summary>Agents take an unknown model without an error and then use another one, so it has to be in their own list.</summary>
    private async Task<string?> CheckModelsAsync(List<AppSetting> settings, SettingsDraft draft, CancellationToken token)
    {
        foreach (var about in settings.Select(s => AppSettingsCatalog.ModelOf(s.Key, draft.Values.SideChatApp)).OfType<(string App, string Model, string Effort)>().Distinct().ToList())
        {
            var (model, effort) = (Catalog.Find(about.Model)!, Catalog.Find(about.Effort)!);
            var (id, level) = (model.Read(draft), effort.Read(draft));
            if (id.Length == 0 && level.Length == 0) continue;
            if (await ModelsAsync(about.App, token) is not { } list) return $"Skyreach could not read which models {about.App} offers, so it cannot check {about.Model}. Try again later.";
            if (id.Length > 0 && list.Find(id) == null) return $"{about.App} does not offer the model \"{id}\". list_settings chat has them all.";
            var levels = Levels(list, id);
            if (level.Length > 0 && !levels.Contains(level))
            {
                if (settings.Contains(effort)) return $"{about.Effort} \"{level}\" does not fit this model. It takes {(levels.Count > 0 ? string.Join(", ", levels) : "no level")}.";
                // The old level belonged to the old model.
                effort.Write(draft, "");
                settings.Add(effort);
                level = "";
            }
            if (level.Length == 0 && list.Find(id) is { NeedsEffort: true }) return $"This model needs a level. Set {about.Effort} too: {string.Join(", ", levels)}.";
        }
        return null;
    }

    private ToolResult Commit(IReadOnlyList<AppSetting> settings, SettingsDraft before, SettingsDraft after, bool confirmed)
    {
        var effects = settings.Select(s => s.Confirm(before, after)).OfType<string>().ToList();
        if (effects.Count > 0 && !confirmed) return NeedsConfirmation(effects);
        var changes = settings.Select(setting =>
        {
            // It may have been decided differently while it waited.
            _waiting.RemoveAll(w => w.Setting == setting);
            var status = Schedule(setting, after) ? setting.Starts ? "started" : "applied" : "waits";
            return new { setting = setting.Key, from = Short(setting.Read(before)), to = Short(setting.Read(after)), status };
        }).ToList();
        _undo = new(settings, before);
        Log.Info($"The chat changed settings: {string.Join(", ", changes.Select(c => $"{c.setting} ({c.status})"))}");
        return Answer(new
        {
            status = changes.Any(c => c.status == "waits") ? "waits" : changes.Any(c => c.status == "started") ? "started" : "applied", changes,
            message = changes.Any(c => c.status == "waits") ? "What waits is applied when this reply has ended and nothing is being read or said." : null
        });
    }

    private static string Short(string text) => text.Length > 200 ? text[..200] + "…" : text;

    private static ToolResult NeedsConfirmation(IReadOnlyList<string> effects) => Answer(new
    {
        status = "needs_confirmation", effects,
        message = "Nothing has changed yet. Tell the user what this does, ask in this chat whether to go on, and end your turn. If they agree, make the same call with confirmed true."
    });

    /// <summary>Apply it now, or when nothing is disturbed any more. False when it waits.</summary>
    private bool Schedule(AppSetting setting, SettingsDraft draft)
    {
        bool Run()
        {
            if (setting.Commit is { } commit) return commit(draft);
            _host.Store.Update(s => setting.Copy(draft.Values, s));
            setting.Apply?.Invoke();
            return true;
        }
        if (May(setting.Timing) && Run()) return true;
        _waiting.Add(new(setting.Key, setting.Timing, Run) { Setting = setting, Draft = draft });
        return false;
    }

    private bool May(Timing timing) => timing switch { Timing.Now => true, Timing.AfterSpeech => _vm.UserIsQuiet, _ => _vm.IsSettled };

    // Waiting

    public bool HasWaiting => _waiting.Count > 0;

    /// <summary>
    /// Run what waited. Called every second. What would interrupt a reply only runs when nothing went on for two calls in a row, because the voice
    /// starts a moment after the text.
    /// </summary>
    public void RunWaiting()
    {
        var settled = _vm.IsSettled;
        var ready = settled && _wasSettled;
        _wasSettled = settled;
        foreach (var waiting in _waiting.ToList())
        {
            if (waiting.Timing == Timing.AfterReply ? !ready || !_vm.IsSettled : !May(waiting.Timing)) continue;
            _waiting.Remove(waiting);
            bool done;
            try { done = waiting.Run(); }
            catch (Exception error)
            {
                Log.Error($"What the chat asked for failed ({waiting.Name})", error);
                Remember(waiting.Name, $"Failed: {error.Message}");
                continue;
            }
            if (done) Remember(waiting.Name, "Done.");
            else _waiting.Add(waiting);
        }
    }

    /// <summary>The user stopped the reply, so what it asked for may not be wanted either.</summary>
    public void Drop(string reason)
    {
        foreach (var waiting in _waiting) Remember(waiting.Name, reason);
        _waiting.Clear();
    }

    private void Remember(string name, string text)
    {
        Log.Info($"App control: {name}: {text}");
        _results.Add(new(name, text, DateTime.UtcNow));
        if (_results.Count > RememberedResults) _results.RemoveAt(0);
    }

    private ToolResult After(string name, Timing timing, Func<bool> run)
    {
        _waiting.RemoveAll(w => w.Name == name);
        _waiting.Add(new(name, timing, run));
        return Answer(new { status = "waits", message = "This happens when this reply has ended. Say so, and end your turn." });
    }

    // Actions

    private static ToolResult Done(string? message = null) => Answer(new { status = "applied", message });
    private static ToolResult Started(string message) => Answer(new { status = "started", message });

    private async Task<ToolResult> ActAsync(string action, JsonElement args, bool confirmed, CancellationToken token)
    {
        if (!AppTools.Actions.Contains(action)) return Refuse("invalid", $"The actions are {string.Join(", ", AppTools.Actions)}.");
        Log.Info($"The chat uses {action}");
        switch (action)
        {
            case AppTools.ShowOverlay: _vm.Show(); return Done();
            case AppTools.HideOverlay:
                _vm.Hide();
                return Done("The overlay is hidden. Free mic is closed and watching has ended. Hold-to-talk still works, and Skyreach's tray icon shows the overlay again.");
            case AppTools.OpenSettings: _vm.OpenSettingsCommand.Execute(null); return Done("The settings window is open.");
            case AppTools.Reconnect: return After(action, Timing.AfterReply, () => { _host.ApplySettings(); _host.Chat.RequestReconnect(); return true; });
            case AppTools.NewChat: return After(action, Timing.AfterReply, () => { _vm.NewChatCommand.Execute(null); return true; });
            case AppTools.ListChats: return await OwnChatsAsync(token) is { } chats ? Answer(new { chats = chats.Select(c => new { id = c.Target, title = c.Title, open = c.IsCurrent ? true : (bool?)null }) }) : NoChats();
            case AppTools.OpenChat:
                if (await OwnChatsAsync(token) is not { } known) return NoChats();
                if (known.FirstOrDefault(c => c.Target == args.Str("chat")) is not { } chat) return Refuse("invalid", "Skyreach has no such chat. list_chats has them all. Chats of other projects open in their own app.");
                if (chat.IsCurrent) return Refuse("invalid", "This chat is already open.");
                var agent = _host.Provider;
                return After(action, Timing.AfterReply, () => { if (agent == _host.Provider) _vm.OpenRecentChat(chat); return true; });
            case AppTools.StopReading: _vm.StopReading(); return Done();
            case AppTools.ClearTasks: _vm.ClearTasksCommand.Execute(null); return Done("Tasks that still run stay in the list.");

            case AppTools.DownloadModel: return await DownloadAsync(args.Str("model"), args.Bool("switch_to_it"), confirmed);
            case AppTools.CancelDownload: return CancelDownload(args.Str("model"));
            case AppTools.DeleteModel: return await DeleteAsync(args.Str("model"), confirmed);
            case AppTools.LoadCodexVoices:
                var loading = LoadCodexVoicesAsync(null);
                if (await EndsAsync(loading, token)) return _codexVoices != null ? Done("list_settings reading has the voices now.") : Refuse("failed", _results.LastOrDefault()?.Text ?? "The voices could not be loaded.");
                return Started("The voices are being loaded. list_settings reading has them in some seconds.");

            case AppTools.UndoSettings:
                if (_undo is not { } undo) return Refuse("invalid", "There is no change of the settings to undo.");
                var (now, then) = (Current(withWaiting: true), Current(withWaiting: true));
                foreach (var setting in undo.Settings) setting.Copy(undo.Before, then);
                var keys = undo.Settings.Select(s => s.Key).ToHashSet();
                if (keys.Contains(AppSettingsCatalog.CodexVoice) && then.CodexVoice.Length == 0) return Refuse("invalid", "The voice from before is not known.");
                if (Catalog.Check(then, keys) is { } problem) return Refuse("invalid", $"This cannot be undone now. {problem}");
                return Commit(undo.Settings, now, then, confirmed);
            case AppTools.CancelPending:
                if (_waiting.Count == 0) return Refuse("invalid", "Nothing waits.");
                Drop("Cancelled before it ran.");
                return Done();

            case AppTools.CheckUpdate:
                if (_host.Updates.IsBusy) return Refuse("busy", _host.Updates.Status);
                if (_host.Updates.Ready) return Refuse("invalid", _host.Updates.Status);
                return await EndsAsync(_host.Updates.CheckAsync(), token) ? Answer(new { status = _host.Updates.Failed ? "failed" : "applied", message = _host.Updates.Status, notes = _host.Updates.Update?.Notes is { Length: > 0 } notes ? notes[..Math.Min(notes.Length, 4000)] : null }, _host.Updates.Failed)
                    : Started("The check goes on. app_status shows the result.");
            case AppTools.InstallUpdate: return InstallUpdate(confirmed);
            case AppTools.ExportLogs:
                var export = Task.Run(() => LogExport.Export(AppPaths.LogDirectory, Version, _host.Platform.Desktop.DownloadsFolder));
                if (!await EndsAsync(export, token))
                {
                    _ = FinishExportAsync(export);
                    return Started("The logs are being packed. app_status shows the file.");
                }
                return export.IsCompletedSuccessfully ? Answer(new { status = "applied", file = export.Result.ArchivePath, day = export.Result.Day.ToString("yyyy-MM-dd"), message = "The file is only on this PC. Nothing was sent." })
                    : Refuse("failed", export.Exception?.InnerException?.Message ?? "The logs could not be packed.");

            case AppTools.Restart:
                if (!confirmed) return NeedsConfirmation(["Closes Skyreach and starts it again. This takes some seconds, and this chat opens again.", .. Lost()]);
                return After(action, Timing.AfterReply, () => { _vm.RequestRestart(); return true; });
            default: // Quit
                if (!confirmed) return NeedsConfirmation(["Closes Skyreach. The user has to start it again themselves.", .. Lost()]);
                return After(action, Timing.AfterReply, () => { _vm.RequestExit(); return true; });
        }
    }

    private static string Version => typeof(AppControl).Assembly.GetName().Version?.ToString(3) ?? "";

    /// <summary>What ends with Skyreach.</summary>
    private IEnumerable<string> Lost()
    {
        if (_host.Agents.Schedules.All.Count(s => !s.Paused) is > 0 and var schedules) yield return $"No scheduled task runs while Skyreach is closed. {schedules} {(schedules == 1 ? "is" : "are")} active.";
        if (_host.Agents.OwnsRunningTask) yield return "Cuts off tasks in other chats that Skyreach runs now.";
        if (_vm.HasDraft) yield return "Loses the message that the user has not sent yet.";
        if (Downloads().Any()) yield return $"Stops a download: {string.Join(", ", Downloads().Select(d => d.ModelKey))}. It goes on from there when it is started again.";
        if (_host.Updates.IsInstalling) yield return "Interrupts the update that is being installed.";
    }

    /// <summary>True when it ended while the agent can wait. It goes on otherwise.</summary>
    private async Task<bool> EndsAsync(Task work, CancellationToken token)
    {
        await Task.WhenAny(work, Task.Delay(Patience, token));
        token.ThrowIfCancellationRequested();
        return work.IsCompleted;
    }

    private async Task FinishExportAsync(Task<LogExportResult> export)
    {
        try { Remember(AppTools.ExportLogs, $"Saved as {(await export).ArchivePath}"); }
        catch (Exception error) { Remember(AppTools.ExportLogs, $"Failed: {error.Message}"); }
    }

    private static ToolResult NoChats() => Refuse("failed", "The chats could not be listed now.");

    /// <summary>Not through the chat itself, which answers such questions only between replies.</summary>
    private async Task<IReadOnlyList<RecentChat>?> OwnChatsAsync(CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(Patience);
        try
        {
            var app = _host.Provider.App;
            var chats = await Task.Run(() => _host.Agents.OwnChatsAsync(app, limit.Token), limit.Token);
            return chats.Select(c => c with { IsCurrent = c.Target == _host.SavedChat }).ToList();
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            Log.Warning($"Could not list Skyreach's chats ({error.GetType().Name}: {error.Message}).");
            return null;
        }
    }

    // Speech models

    private const string NoModel = "There is no such model. list_settings has the models under recording and reading.";

    private async Task<ToolResult> DownloadAsync(string key, bool use, bool confirmed)
    {
        await _host.SpeechModelFiles.FindFitAsync();
        if (_host.SpeechModelFiles.Find(key) is not { } model) return Refuse("invalid", NoModel);
        var reads = SpeechModelService.Reads(model);
        // In this order, so that a voice for audio.cpp is chosen even while the program is still missing.
        (string Setting, string Value)[] choices = !reads ? [(AppSettingsCatalog.SttModel, model.Key)]
            : model.Kind == SpeechModelKind.AudioCppVoice ? [(AppSettingsCatalog.AudioCppModel, model.Key), (AppSettingsCatalog.PlayingBackend, "audiocpp")]
            : [(AppSettingsCatalog.PlayingBackend, SpeechModelService.ReaderOf(model))];
        if (SpeechModels.IsInstalled(model)) return Refuse("invalid", $"{model.Label} is already installed. Use change_settings with {string.Join(" and ", choices.Select(c => $"{c.Setting} {c.Value}"))} to use it.");
        var download = _host.SpeechModelFiles.DownloadOf(model);
        if (download.IsRunning) return Refuse("busy", $"{download.ModelKey} is being downloaded. Wait for it, or use {AppTools.CancelDownload}.");
        if (!confirmed)
            return NeedsConfirmation([$"Downloads {model.Label} for {(reads ? "reading aloud" : "speech recognition")}, {model.SizeLabel}, {(model.GitHubRelease == null ? $"starting with {SpeechModelSource.LabelOf(_host.SpeechDownloadSource)}" : "from GitHub")}.{(AudioCppCatalog.Voice(model.Key) is { } voice ? $" {voice.Note}" : "")}" +
                (use ? " Skyreach then switches to it. Until then, everything stays as it is." : "")]);
        string Chosen() => string.Join("|", choices.Select(c => Catalog.Find(c.Setting)!.Read(Current(withWaiting: true))));
        var chosen = Chosen();
        void End(string text) => Dispatcher.UIThread.Post(() => Remember($"{AppTools.DownloadModel} {model.Key}", text));
        var ended = false;
        void Watch()
        {
            // Without this, nobody would tell about a download that failed.
            if (download.IsRunning || ended) return;
            ended = true;
            download.Changed -= Watch;
            if (download.Error.Length > 0) End(download.Error);
        }
        download.Changed += Watch;
        if (!_host.SpeechModelFiles.Download(model, () => Dispatcher.UIThread.Post(() =>
        {
            if (!use) { End("Installed."); return; }
            if (Chosen() != chosen) { End("Installed. Not switched to it, because something else was chosen meanwhile."); return; }
            foreach (var (setting, value) in choices)
            {
                var (before, after) = (Current(withWaiting: true), Current(withWaiting: true));
                Catalog.Find(setting)!.Write(after, value);
                if (Catalog.Check(after, new HashSet<string> { setting }) is { } problem) { End($"Installed. Not switched to it: {problem}"); return; }
                Commit([Catalog.Find(setting)!], before, after, confirmed: true);
            }
            End("Installed. Skyreach switches to it as soon as nobody speaks.");
        })))
        {
            download.Changed -= Watch;
            return Refuse("busy", "Another model is being downloaded.");
        }
        return Started($"The download has started. app_status shows how far it is.{(use ? " Until it is ready, the current choice stays in use." : "")}");
    }

    private ToolResult CancelDownload(string key)
    {
        var running = Downloads().Where(d => key.Length == 0 || d.ModelKey == key.Trim()).ToList();
        if (running.Count == 0) return Refuse("invalid", "No such download is running.");
        foreach (var download in running) download.Cancel();
        return Done("What was downloaded so far is kept for the next try.");
    }

    private async Task<ToolResult> DeleteAsync(string key, bool confirmed)
    {
        var files = _host.SpeechModelFiles;
        if (files.Find(key) is not { } model) return Refuse("invalid", NoModel);
        if (files.IsDownloading(model)) return Refuse("busy", $"It is being downloaded. Use {AppTools.CancelDownload} first.");
        if (!SpeechModels.IsInstalled(model)) return Refuse("invalid", $"{model.Label} is not installed.");
        if (files.InUse(model) || _waiting.Any(w => w.Setting?.Key == AppSettingsCatalog.SttModel && w.Draft!.Values.SttModel == model.Key || w.Setting?.Key == AppSettingsCatalog.PlayingBackend && SpeechModelService.Reads(model) && w.Draft!.Values.PlayingBackend == SpeechModelService.ReaderOf(model)))
            return Refuse("invalid", $"{model.Label} is in use. Change {(SpeechModelService.Reads(model) ? AppSettingsCatalog.PlayingBackend : AppSettingsCatalog.SttModel)} first.");
        if (!confirmed)
            return NeedsConfirmation([$"Deletes {model.Label} from this PC and frees {model.SizeLabel}. Using it again needs a new download." +
                (model.Key == S.SttModel ? " It is the selected model, so voice messages show no text of their own without it." : "")]);
        return await files.DeleteAsync(model) ? Done() : Refuse("failed", "Windows did not let go of the files. Try again later.");
    }

    private async Task LoadCodexVoicesAsync(string? select)
    {
        var name = select == null ? AppTools.LoadCodexVoices : AppSettingsCatalog.CodexVoice;
        if (_loadingVoices) { Remember(name, "Busy with the voices already. Try again."); return; }
        _loadingVoices = true;
        try
        {
            _codexVoices = await CodexVoices(Localizer.Instance.Language, select, CancellationToken.None);
            Remember(name, select == null ? "Loaded." : _codexVoices.Selected == select ? "Saved in the account." : "Codex did not save the voice.");
        }
        catch (Exception error)
        {
            Log.Warning($"Codex voice settings unavailable ({error.GetType().Name}).");
            Remember(name, "Failed. Codex did not answer, or is not signed in.");
        }
        finally { _loadingVoices = false; }
    }

    private ToolResult InstallUpdate(bool confirmed)
    {
        var updates = _host.Updates;
        if (updates.IsBusy) return Refuse("busy", updates.Status);
        if (updates.Ready) return Refuse("invalid", updates.Status);
        if (updates.Update is not { } update) return Refuse("invalid", $"No update is known. Use {AppTools.CheckUpdate} first.");
        if (!updates.CanInstall) return Refuse("invalid", updates.Status);
        if (!confirmed)
            return NeedsConfirmation([$"Downloads Skyreach {update.Version} from {update.Source}{(update.SizeIsUpperBound ? ", only the files that changed" : $" ({update.DownloadSize / 1048576d:F1} MB)")}, and replaces the program files. " +
                "The new version starts with the next restart, which is a step of its own."]);
        _ = FinishAsync();
        return Started("The update is being downloaded. app_status shows how far it is. A restart then starts the new version.");

        async Task FinishAsync()
        {
            await updates.InstallAsync();
            Remember(AppTools.InstallUpdate, updates.Status);
        }
    }
}
