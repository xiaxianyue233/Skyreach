using System.Text.Encodings.Web;
using System.Text.Json;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Platform;

namespace Skyreach.Core.Chat;

/// <summary>
/// Finds the user's other Codex, Claude Code and Antigravity chats, sends them tasks and waits for the results. It can also follow a turn that
/// is already running there. Each task has its own process, so it goes on while Skyreach's chat does something else. The agent in Skyreach's chat
/// decides what runs side by side, what waits and what is added to a running task. Skyreach only tells it what is possible and how far
/// each message got. It never turns one choice into another. Only IDs, titles and short summaries are saved: after a restart the rest is
/// read from the chat. The exceptions are a task whose message is nowhere else yet, such as one that waits for another one, and a task that was
/// interrupted: see <see cref="Interrupted"/>.
/// </summary>
public sealed partial class AgentTasks : IAgentTools, IAsyncDisposable
{
    private const int KeptInterrupted = 20, KeptDone = 20;
    private const int MostRunning = 20, ShownChats = 40;
    internal const string ClosedEarly = "Skyreach was closed before this task finished. Its chat shows how far it got.";
    /// <summary>Nothing went wrong that anyone knows of, but nothing shows that the work was finished either.</summary>
    internal const string NoAnswer = "It ended without a final answer, so it is not known whether the work is finished.";
    internal const string Unverified = "unverified";
    internal const string ClosedFirst = "Skyreach was closed first.";
    private const string UnknownProject = "Unknown project. Use a folder from find_chats.";
    private static readonly TimeSpan InactiveAfter = TimeSpan.FromDays(21);
    private static readonly TimeSpan Forget = TimeSpan.FromDays(7);
    private static readonly TimeSpan IdleAfter = TimeSpan.FromMinutes(2);
    internal static TimeSpan Patience = TimeSpan.FromHours(12);

    internal sealed record Saved(string Id, string Chat, string ClientId, DateTime Created, bool RanHere, string App = Codex, bool Followed = false,
        string Summary = "", string Title = "", string Folder = "", string? After = null, string? Message = null, List<SavedAddition>? Added = null, ModelRun? Run = null, string? Continues = null, RunOf? Scheduled = null,
        DateTime? ResumeAt = null, int ResumeCount = 0, int ImmediateLimitRetries = 0, bool ResumeDelivered = false, bool IsPostResetRetry = false, string? Problem = null, string? Written = null, TokenUse? Tokens = null,
        bool IsDraft = false, string? DraftNotes = null, string? OldChat = null, string? MovedFrom = null, string? Hash = null, string? Selection = null, ModelChoice? Overrides = null, ModelUse? Actual = null, bool Pc = false,
        bool Read = false, string? Shares = null, WorkPlace? Place = null, bool Waits = false, string? Integrates = null);
    /// <summary>
    /// A task that failed or was stopped, kept for a week so that a later one can continue it, also after a restart. It has the texts too, because
    /// the chat goes on in the same place, and what came before the interruption could no longer be told apart there. One that was completed is here
    /// without its texts, so that its ID and its chat are still known.
    /// </summary>
    internal sealed record Interrupted(string Id, string App, string Chat, DateTime Created, DateTime EndedAt, string Ended, string Problem, string Summary, string Title, string Folder,
        string Message, string Written, string? Continues, TokenUse? Tokens = null, RunOf? Scheduled = null, Delivery Delivery = Delivery.Active, string? ClientId = null, string? OldChat = null, string? MovedFrom = null, ModelChoice? Overrides = null, ModelUse? Actual = null, bool Pc = false, bool Read = false, WorkPlace? Place = null);
    internal sealed record SavedAddition(string Summary, Delivery State);
    internal const string Codex = "codex", Gone = "The chat no longer exists.", TurnGone = "This turn is no longer in the chat.",
        TooLong = "The task took too long.", AppClosed = "The app that ran this was closed before it finished.",
        BecameBusy = "The chat is working on something else.";

    /// <summary>What was added to a task while it ran, and how far it got.</summary>
    private sealed class Addition(string text, string summary)
    {
        public readonly string Text = text, Summary = summary;
        public Delivery State;
    }

    private sealed class AgentTask(string app, string id, string chat, string clientId, DateTime created)
    {
        public volatile string App = app;
        public string Selection = "";
        public readonly string Id = id;
        public volatile string Chat = chat, ClientId = clientId;
        public readonly DateTime Created = created;
        public readonly CancellationTokenSource Stop = new();
        /// <summary>Send nothing if the chat turns out to be busy.</summary>
        public bool Now;
        public volatile Delivery Delivery;
        /// <summary>Use it inside the lock.</summary>
        public readonly List<Addition> Added = [];
        /// <summary>A tool call still waits for this task and tells how it went, so a report would come twice.</summary>
        public bool Answering;
        /// <summary>It has ended, and its schedule is not told yet. The report says what the schedule makes of it.</summary>
        public bool Settling;
        public string Title = "", Folder = "", Message = "", Result = "";
        /// <summary>What the user asked for, in the user's language.</summary>
        public string Summary = "";
        /// <summary>The task that has to be completed before this one is sent. The user asked for both in one message.</summary>
        public volatile string? After;
        /// <summary>It is from before the last start, and Skyreach has not found its turn again yet.</summary>
        public bool Rejoined;
        public DateTime? EndedAt;
        /// <summary>When a task that waited for another one was sent.</summary>
        public DateTime? StartedAt;
        /// <summary>When the agent began to work on it, after every queue. Null when nobody knows.</summary>
        public DateTime? Began;
        /// <summary>How long it had run when a usage limit held it. The wait after that is no work.</summary>
        public TimeSpan? RanUntilLimit;
        /// <summary>It was sent before the last start, and may have begun or even ended while Skyreach was closed.</summary>
        public bool SentBefore;
        /// <summary>The user took it off the list.</summary>
        public bool Dismissed;
        /// <summary>Never empty, so that the user always knows what a line is about.</summary>
        public string Label => Earlier?.Label ?? FirstText(Summary, ClaudeSessions.Preview(Message), Title, Path.GetFileName(Folder), Id);
        /// <summary>The interrupted task that this one goes on with, as the agent said. Both are one piece of work for the user.</summary>
        public AgentTask? Earlier;
        /// <summary>It ended before the last start and is only here so that another task can continue it.</summary>
        public bool Past;
        /// <summary>What the chat had written when a task ended without a result.</summary>
        public string? Written;
        /// <summary>What the user hears about a simple result, or null when the agent of Skyreach's chat has to tell it.</summary>
        public string? Say;
        /// <summary>The title of the chat that it was sent to, when that one had rested and a new one got the task.</summary>
        public volatile string? MovedFrom;
        /// <summary>The chat that the work was in before it went on in this one.</summary>
        public volatile string? OldChat;
        /// <summary>See <see cref="HashOf"/>. Only from before the last start.</summary>
        public string Hash = "";
        /// <summary>The answer to the call that sent it told that.</summary>
        public volatile bool MoveTold;
        /// <summary>What it used, once it has ended. Until then its relay tells.</summary>
        public volatile TokenUse? Tokens;
        public volatile bool RanHere;
        /// <summary>The user's choice for this task, or null to leave the chat's model alone.</summary>
        public bool Pc;
        /// <summary>It changes no files, so it works beside everything else.</summary>
        public bool Read;
        /// <summary>The task whose files this one works on, or "".</summary>
        public string Shares = "";
        /// <summary>Where it works in a Git repository. It stays the same for all that goes on with the task.</summary>
        public volatile WorkPlace? Place;
        /// <summary>Its place in the queue, while it waits for its turn.</summary>
        public volatile WorkQueue<AgentTask>.Ticket? Ticket;
        /// <summary>What it holds until its outcome is known.</summary>
        public IDisposable? Turn;
        /// <summary>The task whose worktree this one brings into the project, or "". No agent does that.</summary>
        public string Integrates = "";
        /// <summary>How far that is.</summary>
        public volatile string Step = "";
        public CodexMcpHost? PcHost;
        public ModelChoice Overrides = new();
        public volatile ModelUse? Actual;
        public volatile ModelRun? Run;
        /// <summary>That the chat uses something else than the choice, or "".</summary>
        public volatile string ModelNote = "";
        /// <summary>Skyreach did not send this. It only reads along, so stopping it leaves the chat alone.</summary>
        public bool Followed;
        /// <summary>The schedule that started it, or that started what it continues.</summary>
        public RunOf? Scheduled { get => _scheduled ?? Earlier?.Scheduled; init => _scheduled = value; }
        private readonly RunOf? _scheduled;
        /// <summary>It is a scheduled task from before the last start, so its result belongs into the summary.</summary>
        public bool ForSummary;
        /// <summary>Skyreach's own chat does it. That shows the result itself, so nothing is reported.</summary>
        public OwnRun? Here;
        public volatile string Note = "";
        public string? Problem;
        /// <summary>Null while it runs.</summary>
        public volatile string? Ended;
        public bool Reported;
        /// <summary>What became of the tasks that waited for this one, for the report.</summary>
        public string? Next;
        /// <summary>When Skyreach will automatically resume this task after a usage limit reset, in UTC.</summary>
        public DateTime? ResumeAt;
        public int ResumeCount;
        public int ImmediateLimitRetries;
        public bool ResumeDelivered;
        public bool IsPostResetRetry;
        /// <summary>True while this task is held before dispatch (awaiting confirmation or counting down).</summary>
        public bool IsDraft;
        /// <summary>What was left of the countdown when it last began or was held. Null for awaiting-confirmation drafts or after launch.</summary>
        public TimeSpan? Countdown;
        /// <summary>When a buffered draft launches automatically, in UTC. Null while the countdown is held, and without one.</summary>
        public DateTime? DispatchAt;
        /// <summary>The countdown has run since it was last set to its full length.</summary>
        public bool CountdownBegun;
        /// <summary>Concise user-language summary / key points shown on the draft card.</summary>
        public string DraftNotes = "";
        public IAgentRelay? Relay;
        public AgentTask With(IEnumerable<Addition> added)
        {
            Added.AddRange(added);
            return this;
        }
        public string State => Ended ?? (IsDraft ? (DispatchAt is { } sendAt ? $"pending dispatch (sends at {sendAt:O})" : Countdown is { } left ? $"pending dispatch (countdown {(CountdownBegun ? "paused" : "starts after the reply")}, {Math.Ceiling(left.TotalSeconds)}s left)" : "awaiting confirmation") : ResumeAt is { } at ? $"waiting for usage limit reset (resumes at {at:O})" : After is { } first ? $"waiting for task {first}" : Ticket?.Blocker is { } blocker ? $"waiting for task {blocker.Id} to finish with the same files or desktop" : Integrates.Length > 0 ? Step.Length > 0 ? Step : "waiting to start" : Note.Length > 0 ? Waiting(Note) : Followed || Relay is { OwnsRunningTask: true } or { RunsElsewhere: true } ? "working" : "waiting to start");
        public bool Works => Ended == null && !IsDraft && Relay is { OwnsRunningTask: true } or { RunsElsewhere: true };
        public bool CanSteer => Works && Relay!.CanSteer;
        /// <summary>In another app only the user can stop it. While it is being handed over, nobody knows yet.</summary>
        public bool CanStop => Ended == null && !Followed && (IsDraft || Here != null || After != null || ResumeAt != null || Relay is { OwnsRunningTask: true } || Relay is not { RunsElsewhere: true } && Delivery != Delivery.Sending);
    }

    private readonly Func<CodexAccount, CancellationToken, Task<ICodexAppServer>> _connect;
    private readonly TimeProvider _clock;
    private readonly IReadOnlyList<IOtherAgent> _others;
    /// <summary>See <see cref="CodexAppServerBackend.IsOpen"/>.</summary>
    internal Func<string, bool?>? IsOpen { get; init; }
    private readonly string _path, _interruptedPath;
    private string? _savedInterrupted;
    private readonly ProjectSummaries _summaries;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Lock _gate = new();
    private readonly List<AgentTask> _tasks = [];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, CodexPool> _codex = new();
    private volatile bool _closing;

    private sealed class CodexPool
    {
        public readonly SemaphoreSlim Using = new(1);
        public ICodexAppServer? Server;
        public Timer? Idle;
    }

    /// <summary>What the task that is being sent is about.</summary>
    public event Action<string>? Sending;
    /// <summary>A task may be waiting for the user: what it is about and what to do.</summary>
    public event Action<string, string>? NeedsUser;
    /// <summary>See <see cref="NextReport"/>.</summary>
    public event Action? ReportReady;

    public AgentTasks()
        : this(async (account, token) => await CodexAppServer.StartAsync(token, forTasks: true, account: account), AppPaths.ConfigDirectory, TimeProvider.System, new ClaudeTasks(ClaudeSessions.Local(), ClaudeCli.Find), Antigravity.AntigravityTasks.Local())
    {
        IsOpen = CodexThreads.IsOpen;
        ConnectPc = async (account, host, token) => await CodexAppServer.StartAsync(token, host, forTasks: true, account: account);
    }

    internal AgentTasks(Func<CancellationToken, Task<ICodexAppServer>> connect, string directory, params IOtherAgent[] others) : this((_, token) => connect(token), directory, TimeProvider.System, others) { }

    internal AgentTasks(Func<CancellationToken, Task<ICodexAppServer>> connect, string directory, TimeProvider clock, params IOtherAgent[] others) : this((_, token) => connect(token), directory, clock, others) { }

    internal AgentTasks(Func<CodexAccount, CancellationToken, Task<ICodexAppServer>> connect, string directory, TimeProvider clock, params IOtherAgent[] others)
    {
        _clock = clock;
        Schedules = new(directory, clock);
        _worktrees = new(directory);
        Schedules.Changed += () => Changed?.Invoke();
        _others = others;
        _connect = connect;
        _path = Path.Combine(directory, "agent-tasks.json");
        _interruptedPath = Path.Combine(directory, "interrupted-tasks.json");
        _summaries = new(Path.Combine(directory, "project-summaries.json"));
    }

    public static bool IsCodex(string app) => CodexAccounts.IsCodex(app);
    private static CodexAccount RequireCodex(string app) => CodexAccounts.Of(app) ?? throw new AgentError(CodexAccounts.Missing(app));

    private volatile bool _denied;

    /// <summary>The user turned this on or off.</summary>
    public void Allow(bool allowed)
    {
        _denied = !allowed;
        if (!allowed) Desktop = null;
    }

    private const string NoPc = "Desktop verification requires PC control and agent tasks enabled in Skyreach.";
    private volatile IDesktopControl? _desktop;
    public IDesktopControl? Desktop
    {
        get => _desktop;
        set
        {
            lock (_gate)
            {
                if (_desktop == value) return;
                _desktop = value;
                foreach (var task in _tasks)
                    if (task.PcHost is { } host) host.Desktop = null;
            }
        }
    }

    internal Func<CodexAccount, CodexMcpHost, CancellationToken, Task<ICodexAppServer>>? ConnectPc { get; init; }

    private CodexAppServerBackend TaskBackend(AgentTask task)
    {
        var account = RequireCodex(task.App);
        var host = task.PcHost;
        if (host != null && ConnectPc == null) throw new AgentError(NoPc);
        return new CodexAppServerBackend(t => host == null ? _connect(account, t) : ConnectPc!(account, host, t))
        {
            Account = account, Patience = Patience, IsOpen = IsOpen, Run = task.Run, Unfit = model => Unfit(task, model),
            TaskTools = host
        };
    }

    /// <summary>A task still runs or its result is not in Skyreach's chat yet. Chats that Skyreach only follows do not count.</summary>
    public bool HasOpenTasks { get { lock (_gate) return _tasks.Any(t => t is { Followed: false, Reported: false }); } }
    /// <summary>Skyreach runs a task itself now, so it ends when Skyreach does.</summary>
    public bool OwnsRunningTask { get { lock (_gate) return _tasks.Any(t => t is { Ended: null, Relay.OwnsRunningTask: true }); } }

    /// <summary>Go on waiting for the tasks from before Skyreach was closed.</summary>
    public void Start()
    {
        var saved = (SavedFile.Read<List<Saved>>(_path) ?? []).Where(s => UtcNow - s.Created <= Forget).ToList();
        var interrupted = (SavedFile.Read<List<Interrupted>>(_interruptedPath) ?? []).Where(i => UtcNow - i.EndedAt <= Forget && saved.All(s => s.Id != i.Id)).OrderBy(i => i.EndedAt).ToList();
        var past = interrupted.Select(i => new AgentTask(i.App, i.Id, i.Chat, i.ClientId ?? "", i.Created)
        {
            Pc = i.Pc, Read = i.Read, Place = i.Place, Summary = i.Summary, Title = i.Title, Folder = i.Folder, Message = i.Message, Written = i.Written, Tokens = i.Tokens, Problem = i.Problem, Ended = i.Ended, EndedAt = i.EndedAt,
            Overrides = i.Overrides ?? new(), Actual = i.Actual, Delivery = i.Delivery, Reported = true, Past = true, Scheduled = i.Scheduled, OldChat = i.OldChat, MovedFrom = i.MovedFrom, MoveTold = true
        }).ToList();
        var tasks = saved
            .Select(s => new AgentTask(s.App, s.Id, s.Chat, s.ClientId, s.Created)
            {
                Read = s.Read, Shares = s.Shares ?? "", Place = s.Place, Integrates = s.Integrates ?? "",
                Pc = s.Pc, RanHere = s.RanHere, Followed = s.Followed, Rejoined = s.ResumeAt == null && !s.IsDraft && !s.Waits, Summary = s.Summary, Title = s.Title, Folder = s.Folder, After = s.After, Message = s.Message ?? "", Run = s.Run, Overrides = s.Overrides ?? new(), Actual = s.Actual,
                // Stale countdown drafts never auto-fire after an app restart: there is no countdown, so they await explicit Send or Cancel.
                Selection = s.Selection ?? "", IsDraft = s.IsDraft, DraftNotes = s.DraftNotes ?? "",
                Delivery = s.IsDraft ? Delivery.NotSent : s.ResumeAt != null ? (s.ResumeDelivered ? Delivery.Active : Delivery.NotSent) : s.After == null && !s.Waits ? Delivery.Sending : Delivery.Queued,
                Scheduled = s.Scheduled, ForSummary = s.Scheduled != null,
                ResumeAt = s.ResumeAt, ResumeCount = s.ResumeCount, ImmediateLimitRetries = s.ImmediateLimitRetries, ResumeDelivered = s.ResumeDelivered, IsPostResetRetry = s.IsPostResetRetry,
                Problem = s.Problem, Written = s.Written, Tokens = s.Tokens, OldChat = s.OldChat, MovedFrom = s.MovedFrom, Hash = s.Hash ?? ""
            }.With((s.Added ?? []).Select(a => new Addition("", a.Summary) { State = a.State }))).ToList();
        foreach (var task in tasks) task.SentBefore = task is { Rejoined: true, After: null };
        foreach (var task in tasks) TakeResult(task);
        foreach (var task in tasks.Where(t => t.Integrates.Length > 0)) (task.Problem, task.EndedAt, task.Delivery, task.Rejoined, task.Ended) = (ClosedIntegrating, UtcNow, Delivery.Active, false, "failed");
        // These never left. The ones that run already come first, so they keep their files.
        var held = saved.Where(s => s.Waits).Select(s => s.Id).ToHashSet();
        lock (_gate)
        {
            _tasks.AddRange([.. past, .. tasks]);
            foreach (var (id, first) in saved.Select(s => (s.Id, s.Continues)).Concat(interrupted.Select(i => (i.Id, i.Continues))))
                if (first != null && first != id) _tasks.First(t => t.Id == id).Earlier = _tasks.FirstOrDefault(t => t.Id == first);
        }
        _summaryUntil = DateTime.UtcNow + SummaryWait;
        StartQuotaResumes();
        Schedules.Start(run => tasks.FirstOrDefault(t => t.Scheduled?.Run == run)?.Id);
        // A task that waits is sent when the other one is completed. Without that one, nobody knows whether it ever was.
        List<AgentTask> lost;
        lock (_gate) lost = tasks.Where(t => t.After is { } first && _tasks.All(o => o.Id != first)).ToList();
        foreach (var task in lost) DropFollowUp(task, FirstUnknown, report: true);
        foreach (var task in tasks.Where(t => t is { After: null, ResumeAt: null, IsDraft: false, Ended: null }).OrderBy(t => held.Contains(t.Id)))
        {
            if (held.Contains(task.Id))
            {
                _ = RunAsync(task, stop => DeliverAsync(task, stop));
                continue;
            }
            List<WorkQueue<AgentTask>.Claim> claims = task.Followed ? [] : [.. task.Pc ? [new(DesktopKey)] : Array.Empty<WorkQueue<AgentTask>.Claim>(), .. task.Place is { } at ? [new(at.Top, task.Read)] : Array.Empty<WorkQueue<AgentTask>.Claim>()];
            var ticket = claims.Count == 0 ? null : _queue.Enter(task, claims);
            if (!IsCodex(task.App))
            {
                if (_others.FirstOrDefault(o => o.App == task.App) is { } other)
                    _ = RunAsync(task, async token =>
                    {
                        task.Turn = ticket;
                        var relay = OtherRelay(task, other);
                        if ((await other.ChatsAsync(token)).FirstOrDefault(c => c.Id == task.Chat) is not { } chat) return new(false, Gone, "");
                        (task.Title, task.Folder) = (chat.Title, _worktrees.ProjectOf(chat.Folder));
                        return task.Followed ? await relay.FollowAsync(chat, task.ClientId, token)
                            : await relay.RejoinAsync(chat, task.Id, task.ClientId, task.RanHere, token);
                    });
                continue;
            }
            if (CodexAccounts.Of(task.App) == null) continue;
            _ = RunAsync(task, async token =>
            {
                task.Turn = ticket;
                var relay = NewRelay(task);
                relay.RejoiningPc = task.Pc;
                Describe(task, await QueryAsync(task.App, "thread/read", new { threadId = task.Chat, includeTurns = false }, token));
                return task.Followed ? await relay.FollowAsync(task.Chat, task.ClientId, token)
                    : await relay.RejoinAsync(task.Chat, task.ClientId, task.RanHere, token);
            });
        }
    }

    private async Task<RelayResult> DeliverAsync(AgentTask task, string message, CancellationToken token)
    {
        if (!task.Pc) return await DispatchAsync(task, message, token);
        await using var host = new CodexMcpHost(lifetime: Timeout.InfiniteTimeSpan);
        lock (_gate)
        {
            if (_closing || _denied || Desktop == null || !IsCodex(task.App) || IsOwn(task.Folder)) return new(false, NoPc, "");
            host.Desktop = Desktop;
            task.PcHost = host;
        }
        using var stop = token.Register(() => host.Desktop = null);
        try
        {
            try { await host.StartAsync(); }
            catch (Exception e) when (e is IOException or InvalidOperationException)
            {
                return new(false, "Skyreach could not start the private PC tools for this task.", "");
            }
            return await DispatchAsync(task, message, token);
        }
        finally
        {
            host.Bind(null);
            host.Desktop = null;
            lock (_gate) task.PcHost = null;
        }
    }

    private async Task<RelayResult> DispatchAsync(AgentTask task, string message, CancellationToken token)
    {
        var isNew = task.Chat.Length == 0;
        var isSide = isNew && IsOwn(task.Folder);
        // The message goes to the project of the task, and the agent starts where the task works.
        var folder = FolderOf(task);
        if (!isSide && (isNew || !IsCodex(task.App)) && !Directory.Exists(folder)) return new(false, task.Place is { IsOwn: true } ? $"The worktree of this task, {folder}, no longer exists." : "The project's folder no longer exists.", "");
        await ChooseModelAsync(task, token);
        if (!IsCodex(task.App))
        {
            if (_others.FirstOrDefault(o => o.App == task.App) is not { } other) return new(false, "Skyreach does not support this app.", "");
            var relay = OtherRelay(task, other);
            // Closing disposes only the relays it can see, and this one may have come after that.
            if (_closing) return await DropAsync(relay);
            if (isNew)
                return other.CannotStart(folder) is { } reason ? new(false, reason, "")
                    : await relay.StartAsync(folder, task.Title, task.Id, message, token);
            return (await other.ChatsAsync(token)).FirstOrDefault(c => c.Id == task.Chat) is { } chat
                ? await relay.SendAsync(chat, task.Id, message, task.Now, token) : new(false, Gone, "");
        }
        if (CodexAccounts.Of(task.App) == null) return new(false, CodexAccounts.Missing(task.App), "");
        CodexAppServerBackend? starter = null;
        string? projectId = null;
        if (isNew)
        {
            projectId = isSide
                ? await UseAsync(task.App, server => CodexProjects.EnsureAsync(server, new ChatProject(task.Folder, ChatProject.ManagedName, "Codex"), token), token)
                : (await ProjectsAsync(task.App, token)).FirstOrDefault(p => p.Folder.Equals(task.Folder, StringComparison.OrdinalIgnoreCase)).Id;
            string created;
            try { (created, starter) = await StartCodexAsync(task, folder, projectId, task.Title, token); }
            catch (Exception error) when (isSide && task.Overrides.IsDefault && task.Run != null && error is AgentError or CodexAppServerException { Refused: true })
            {
                // Nothing was sent yet.
                SideWithoutChoice(task, error);
                (created, starter) = await StartCodexAsync(task, folder, projectId, task.Title, token);
            }
            if (_closing) return await DropAsync(starter);
            task.Chat = created;
            Save();
        }
        var codex = NewRelay(task, starter);
        if (_closing) return await DropAsync(codex);
        var result = await codex.RelayAsync(task.Chat, message, task.ClientId, token, now: task.Now && !isNew);
        if (!isSide || !task.Overrides.IsDefault || token.IsCancellationRequested || !ModelRefused(task, result)) return result;
        // Codex takes any model for a new chat, and the first turn finds out. Nothing was done there, so the message goes to another chat, once.
        SideWithoutChoice(task, new AgentError(result.Error!));
        (var again, starter) = await StartCodexAsync(task, folder, projectId, task.Title, token);
        if (_closing) return await DropAsync(starter);
        lock (_gate) (task.Chat, task.ClientId, task.Delivery, task.RanHere) = (again, Guid.NewGuid().ToString(), Delivery.Sending, false);
        Save();
        var second = NewRelay(task, starter);
        await codex.DisposeAsync();
        return _closing ? await DropAsync(second) : await second.RelayAsync(again, message, task.ClientId, token);
    }

    private static async Task<RelayResult> DropAsync(IAgentRelay relay)
    {
        await relay.DisposeAsync();
        return new(false, "Stopped", "");
    }

    public async Task<ToolResult> CallAsync(string tool, JsonElement args, bool maySend, CancellationToken token)
    {
        string Field(string name) => args.Str(name).Trim();
        try
        {
            return tool switch
            {
                AgentTools.Find => await FindAsync(Field("app"), Field("project"), Field("search"), token),
                AgentTools.ReadChat when !args.Bool("follow") => await ReadChatAsync(Field("chat"), token),
                AgentTools.ReadChat when !maySend => new("This message is a report, not a request from the user. Follow a chat only when the user asks for it.", true),
                AgentTools.ReadChat => await FollowAsync(Field("chat"), token),
                AgentTools.ReadProject => await ReadProjectAsync(Field("project"), token),
                AgentTools.Remember => await RememberAsync(Field("project"), Field("summary"), Field("language"), token),
                AgentTools.Send or AgentTools.Create or AgentTools.Integrate when !maySend => new("This message is a report, not a request from the user. Suggest the next task and let the user decide.", true),
                AgentTools.Create => await CreateAsync(Field("name"), Field("parent"), token),
                AgentTools.Send => await SendAsync(Field("app"), Field("chat"), Field("project"), Field("message"), Field("when"), Field("summary"), Field("after"), Field("continues"), token, dispatch: Field("dispatch"), notes: Field("notes"), workload: Field("workload"), pc: args.Prop("pc").ValueKind == JsonValueKind.True, overrides: new(Field("model"), Field("effort")), work: Field("work"), sameWork: Field("same_work_as")),
                AgentTools.Integrate => Integrate(Field("id"), Field("verify"), Field("conflicts")),
                AgentTools.Steer when !maySend => new("This message is a report, not a request from the user. Suggest the change and let the user decide.", true),
                AgentTools.Steer => await SteerAsync(Field("id"), Field("message"), Field("summary"), Field("notes"), Field("dispatch"), Field("app"), new(Field("model"), Field("effort")), token),
                AgentTools.Status => Status(),
                AgentTools.Stop => await StopAsync(Field("id"), token),
                ScheduleTools.List or ScheduleTools.Save or ScheduleTools.Delete or ScheduleTools.Run => await ScheduleAsync(tool, args, maySend, token),
                _ => new("Unknown tool.", true)
            };
        }
        catch (CodexAppServerException error)
        {
            Log.Warning($"Agent tool {tool} failed: {error.Message}");
            return new($"Codex could not do this: {error.Message}", true);
        }
    }

    // Finding

    /// <summary>What is left of the Codex subscription. The details of earned resets would take Codex another request.</summary>
    public Task<JsonElement> CodexLimitsAsync(CancellationToken token) => CodexLimitsAsync(Codex, token);

    /// <summary>What is left of one Codex account's subscription ("codex" or "codex@id").</summary>
    public Task<JsonElement> CodexLimitsAsync(string app, CancellationToken token) => QueryAsync(app, "account/rateLimits/read", new { excludeResetCreditDetails = true }, token);

    private Task<JsonElement> QueryAsync(string method, object parameters, CancellationToken token) =>
        QueryAsync(Codex, method, parameters, token);

    private Task<JsonElement> QueryAsync(string app, string method, object parameters, CancellationToken token) =>
        UseAsync(app, server => server.CallAsync(method, parameters, token), token);

    private Task<T> UseAsync<T>(Func<ICodexAppServer, Task<T>> ask, CancellationToken token) =>
        UseAsync(Codex, ask, token);

    private async Task<T> UseAsync<T>(string app, Func<ICodexAppServer, Task<T>> ask, CancellationToken token)
    {
        var account = RequireCodex(app);
        var pool = _codex.GetOrAdd(account.App, _ => new CodexPool());
        await pool.Using.WaitAsync(token);
        try
        {
            pool.Idle ??= new Timer(_ => _ = CloseIdleAsync(pool));
            for (var again = pool.Server != null; ; again = false)
            {
                pool.Server ??= await _connect(account, _shutdown.Token).WaitAsync(token);
                try { return await ask(pool.Server); }
                catch (CodexAppServerException error) when (!error.Refused)
                {
                    await DropServerAsync(pool);
                    // It may have ended since the last question.
                    if (!again) throw;
                }
            }
        }
        finally
        {
            if (!_closing) pool.Idle?.Change(IdleAfter, Timeout.InfiniteTimeSpan);
            pool.Using.Release();
        }
    }

    private static async Task DropServerAsync(CodexPool pool)
    {
        var server = pool.Server;
        pool.Server = null;
        if (server != null) await server.DisposeAsync();
    }

    private static async Task CloseIdleAsync(CodexPool pool)
    {
        if (!await pool.Using.WaitAsync(0)) return;
        try { await DropServerAsync(pool); }
        finally { pool.Using.Release(); }
    }

    private static string Clean(string folder) => folder.Length == 0 ? "" : Path.TrimEndingDirectorySeparator(folder);
    /// <summary>The agent that runs side chats (project "side"): codex, claude, or antigravity.</summary>
    public string SideApp { get; set; } = Codex;

    private static string SideFolderFor(string app) =>
        IsCodex(app) ? LocalProjects.CodexFolder
        : app == "antigravity" ? LocalProjects.AntigravityFolder
        : LocalProjects.DefaultFolder;

    private static bool IsOwn(string folder) => LocalProjects.IsManaged(new ChatProject(folder, "", ""));

    private async Task<List<JsonElement>> ThreadsAsync(string app, string project, string search, int limit, CancellationToken token)
    {
        var query = new Dictionary<string, object> { ["limit"] = limit, ["sortKey"] = "updated_at" };
        if (project.Length > 0) query["cwd"] = project;
        if (search.Length > 0) query["searchTerm"] = search;
        var found = (await QueryAsync(app, "thread/list", query, token)).Items("data").ToList();
        foreach (var folder in project.Length > 0 ? _worktrees.FoldersOf(project) : [])
        {
            query["cwd"] = folder;
            found.AddRange((await QueryAsync(app, "thread/list", query, token)).Items("data"));
        }
        return found.Where(t => Clean(t.Str("cwd")) is { Length: > 0 } folder && !IsOwn(folder)).ToList();
    }

    private async Task<List<(string Id, string Name, string Folder, DateTime Active)>> ProjectsAsync(string app, CancellationToken token)
    {
        try
        {
            return (await QueryAsync(app, "project/list", new { limit = 200 }, token)).Items("data")
                .SelectMany(p => p.Items("roots").Select(r => (Id: p.Str("id"), Name: p.Str("name"), Folder: Clean(r.Str("path")),
                    Active: DateTime.UnixEpoch.AddSeconds(p.Num("recencyAt") ?? p.Num("updatedAt") ?? 0))))
                .Where(p => p.Folder.Length > 0 && !IsOwn(p.Folder) && _worktrees.Of(p.Folder) == null).ToList();
        }
        // Older versions of Codex have chats and folders only.
        catch (CodexAppServerException error) when (error.Refused) { return []; }
    }

    private async Task<List<(string Id, string Name, string Folder, DateTime Active)>> ProjectsAsync(CancellationToken token)
    {
        var all = new List<(string Id, string Name, string Folder, DateTime Active)>();
        foreach (var account in CodexAccounts.All)
        {
            try { all.AddRange(await ProjectsAsync(account.App, token)); }
            catch (Exception error) when (!account.IsDefault && error is CodexAppServerException or AgentError or IOException)
            {
                Log.Warning($"Could not list projects of {account.App} ({error.GetType().Name}).");
            }
        }
        return all;
    }

    private async Task<bool> KnownAsync(string folder, CancellationToken token) =>
        folder.Length > 0 && Path.IsPathFullyQualified(folder) && !IsOwn(folder) && Directory.Exists(folder) &&
        (Created(folder) || (await ProjectsAsync(token)).Any(p => p.Folder.Equals(folder, StringComparison.OrdinalIgnoreCase))
            || (await ChatsAsync("", folder, "", 1, token)).Count > 0);

    private static readonly JsonSerializerOptions Compact = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };
    private static ToolResult Answer(object value) => new(JsonSerializer.Serialize(value, Compact));

    private static DateTime Updated(JsonElement thread) => DateTime.UnixEpoch.AddSeconds(thread.Num("updatedAt") ?? 0);
    private static string Ago(DateTime time) => (DateTime.UtcNow - time) switch
    {
        { TotalMinutes: < 60 } t => $"{Math.Max(0, (int)t.TotalMinutes)} min ago",
        { TotalHours: < 48 } t => $"{(int)t.TotalHours} h ago",
        var t => $"{(int)t.TotalDays} days ago"
    };

    private object Row(OtherChat chat)
    {
        List<string> tasks;
        lock (_gate) tasks = _tasks.Where(t => t.Ended == null && t.Chat == chat.Id).Select(t => t.Id).ToList();
        return new { id = chat.Id, app = chat.App, title = chat.Title, project = chat.Folder, active = Ago(chat.Active), running_tasks = tasks.Count > 0 ? tasks : null, read_only = chat.CannotContinue != null ? true : (bool?)null };
    }

    private async Task<List<OtherChat>> OtherChatsAsync(string app, string project, string search, CancellationToken token) =>
        (await Task.WhenAll(_others.Where(o => app.Length == 0 || o.App == app).Select(o => o.ChatsAsync(token)))).SelectMany(c => c).Select(c => c with { Folder = _worktrees.ProjectOf(c.Folder) })
            .Where(c => c.Folder.Length > 0 && !IsOwn(c.Folder) && (project.Length == 0 || c.Folder.Equals(project, StringComparison.OrdinalIgnoreCase))
                && (search.Length == 0 || c.Title.Contains(search, StringComparison.OrdinalIgnoreCase))).ToList();

    private async Task<List<OtherChat>> ChatsAsync(string app, string project, string search, int limit, CancellationToken token)
    {
        var chats = IsCodex(app) ? [] : await OtherChatsAsync(app, project, search, token);
        if (app.Length == 0)
        {
            foreach (var account in CodexAccounts.All)
            {
                try
                {
                    chats = [.. chats, .. (await ThreadsAsync(account.App, project, search, limit, token))
                        .Select(t => new OtherChat(account.App, t.Str("id"), CodexThreads.Title(t), _worktrees.ProjectOf(Clean(t.Str("cwd"))), Updated(t)))];
                }
                catch (Exception error) when (!account.IsDefault && error is CodexAppServerException or AgentError or IOException)
                {
                    Log.Warning($"Could not list chats of {account.App} ({error.GetType().Name}).");
                }
            }
        }
        else if (IsCodex(app))
        {
            chats = [.. chats, .. (await ThreadsAsync(app, project, search, limit, token))
                .Select(t => new OtherChat(app, t.Str("id"), CodexThreads.Title(t), _worktrees.ProjectOf(Clean(t.Str("cwd"))), Updated(t)))];
        }
        return chats.OrderByDescending(c => c.Active).ToList();
    }

    /// <summary>The latest of Skyreach's own chats with one agent, for opening one of them. Tasks never see these.</summary>
    public async Task<IReadOnlyList<RecentChat>> OwnChatsAsync(string app, CancellationToken token)
    {
        if (IsCodex(app))
            return (await QueryAsync(app, "thread/list", new { limit = 50, cwd = LocalProjects.CodexFolder }, token)).Items("data").Where(CodexThreads.IsManaged)
                .Select(t => new RecentChat(CodexThreads.Title(t), t.Str("id"), false)).ToList();
        if (_others.FirstOrDefault(o => o.App == app) is not { } other) return [];
        return (await other.ChatsAsync(token)).Where(c => c.CannotContinue == null && IsOwn(c.Folder)).OrderByDescending(c => c.Active).Take(50).Select(c => new RecentChat(c.Title, c.Id, false)).ToList();
    }

    private ToolResult? WrongApp(string app)
    {
        if (app.Length == 0 || _others.Any(o => o.App == app)) return null;
        if (IsCodex(app)) return CodexAccounts.Of(app) != null ? null : new(CodexAccounts.Missing(app), true);
        return new($"App has to be one of: {string.Join(", ", CodexAccounts.All.Select(a => a.App).Concat(_others.Select(o => o.App)))}. Skyreach supports no other agents yet.", true);
    }

    private async Task<ToolResult> FindAsync(string app, string project, string search, CancellationToken token)
    {
        if (WrongApp(app) is { } wrong) return wrong;
        var threads = await ChatsAsync(app, Clean(project), search, 100, token);
        if (project.Length > 0 || search.Length > 0)
            return Answer(new { chats = threads.Take(ShownChats).Select(Row), more = threads.Count > ShownChats ? true : (bool?)null });
        var names = (app.Length == 0 ? await ProjectsAsync(token) : IsCodex(app) ? await ProjectsAsync(app, token) : []).DistinctBy(p => p.Folder, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(p => p.Folder, StringComparer.OrdinalIgnoreCase);
        var latest = threads.GroupBy(t => t.Folder, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Max(t => t.Active), StringComparer.OrdinalIgnoreCase);
        var apps = threads.ToLookup(t => t.Folder, t => t.App, StringComparer.OrdinalIgnoreCase);
        foreach (var known in names.Values)
            if (known.Active > latest.GetValueOrDefault(known.Folder)) latest[known.Folder] = known.Active;
        // A deleted folder cannot take a task.
        var projects = latest.Where(p => Directory.Exists(p.Key)).OrderByDescending(p => p.Value).Select(p =>
            {
                var (folder, active) = p;
                var summary = _summaries.Get(folder);
                var name = names.GetValueOrDefault(folder).Name;
                return new
                {
                    folder, apps = apps[folder].Distinct(), name = name == Path.GetFileName(folder) ? null : name, summary = summary?.Summary, language = summary?.Language,
                    summary_outdated = summary?.Outdated == true ? true : (bool?)null,
                    active = Ago(active), inactive = DateTime.UtcNow - active > InactiveAfter ? true : (bool?)null
                };
            });
        return Answer(new { projects, latest_chats = threads.Take(ShownChats).Select(Row) });
    }

    private async Task<(string App, JsonElement Thread)?> ThreadAsync(string id, CancellationToken token)
    {
        if (!Guid.TryParse(id, out _)) return null;
        foreach (var account in CodexAccounts.All)
        {
            try
            {
                var thread = (await QueryAsync(account.App, "thread/read", new { threadId = id, includeTurns = false }, token)).Prop("thread");
                if (thread.Str("id") == id && Clean(thread.Str("cwd")) is { Length: > 0 } folder && !IsOwn(folder))
                    return (account.App, thread);
            }
            catch (CodexAppServerException error) when (error.Refused || !account.IsDefault) { }
            catch (Exception error) when (!account.IsDefault && error is AgentError or IOException) { }
        }
        return null;
    }

    private async Task<(IOtherAgent Agent, OtherChat Chat)?> OtherChatAsync(string id, CancellationToken token)
    {
        foreach (var other in _others)
            if ((await other.ChatsAsync(token)).FirstOrDefault(c => c.Id == id) is { } chat && !IsOwn(chat.Folder)) return (other, chat);
        return null;
    }

    private static readonly ToolResult UnknownChat = new("Unknown chat. Use an id from find_chats.", true);

    private async Task<List<JsonElement>> TurnsAsync(string app, string chat, int limit, CancellationToken token)
    {
        try
        {
            return (await QueryAsync(app, "thread/turns/list", new { threadId = chat, itemsView = "summary", limit, sortDirection = "desc" }, token)).Items("data").ToList();
        }
        catch (CodexAppServerException error) when (error.Refused) { return []; }
    }

    /// <summary>One page of a main chat of Skyreach with everything in it, newest turn first. For <see cref="PastChats"/>, which only reads.</summary>
    internal Task<JsonElement> OwnTurnsAsync(string app, string chat, string? cursor, CancellationToken token) =>
        QueryAsync(app, "thread/turns/list", new { threadId = chat, itemsView = "full", limit = 10, sortDirection = "desc", cursor }, token);

    private static string Cut(string text) => text.Length > 1200 ? text[..1200] + "…" : text;

    private async Task<ToolResult> ReadChatAsync(string id, CancellationToken token)
    {
        if (await OtherChatAsync(id, token) is var (other, chat))
        {
            var history = await other.HistoryAsync(chat, token);
            var work = other.Busy(id) ? At(other.App, id, other) : null;
            return Answer(new
            {
                app = other.App, title = chat.Title, project = chat.Folder, active = Ago(chat.Active), working_now = work != null,
                can_steer = work?.CanSteer, can_stop = work?.CanStop, limits = work?.Limits,
                latest_turn = Shown(id, await other.LatestAsync(chat, token)),
                messages = history.TakeLast(6).Select(m => new { from = m.Author, text = Cut(m.Text) })
            });
        }
        if (await ThreadAsync(id, token) is not var (codexApp, thread)) return UnknownChat;
        var turns = await TurnsAsync(codexApp, id, 3, token);
        var running = turns.Count > 0 && Running(id, turns[0]) ? At(codexApp, id, null) : null;
        return Answer(new
        {
            app = codexApp, title = CodexThreads.Title(thread), project = Clean(thread.Str("cwd")), active = Ago(Updated(thread)),
            working_now = running != null, can_steer = running?.CanSteer, can_stop = running?.CanStop, limits = running?.Limits,
            latest_turn = Shown(id, CodexTurn(id, turns)),
            messages = CodexThreads.History(turns.AsEnumerable().Reverse()).Select(m => new { from = m.Author, text = Cut(m.Text) })
        });
    }

    // Following

    private bool Running(string chat, JsonElement turn) => CodexThreads.IsRunning(turn) && IsOpen?.Invoke(chat) != false;

    private ChatTurn? CodexTurn(string chat, List<JsonElement> turns)
    {
        if (turns.Count == 0) return null;
        var (turn, running) = (turns[0], Running(chat, turns[0]));
        var answer = CodexThreads.ReplyParts(turn.Items("items"), includeProgress: false).LastOrDefault() ?? "";
        return new(turn.Str("id"), running, CodexThreads.Asked(turn), answer,
            running ? null : CodexThreads.IsRunning(turn) ? AppClosed : CodexThreads.TurnError(turn) ?? CodexThreads.Unanswered(answer),
            Sent: string.Join(' ', turn.Items("items").Select(i => i.Str("clientId")).Where(i => i.Length > 0)));
    }

    private static string Ending(string? problem) => problem switch { null => "completed", "Stopped" => "stopped", NoAnswer => Unverified, _ => "failed" };
    /// <summary>A long command looks the same as a request that Skyreach cannot see, so this is no reason to say that the user is needed.</summary>
    private static string Waiting(string note) => note == CodexAppServerBackend.NoProgress ? "working, but no progress for a while" : "may be waiting for the user";
    private static string? NeedsUserNow(string note) => note == CodexAppServerBackend.NoProgress ? null : Optional(note);
    private static string FirstText(params string[] texts) => texts.FirstOrDefault(t => t.Length > 0) ?? "";
    private static string? Optional(string text) => text.Length > 0 ? text : null;

    /// <summary>Skyreach's task for this turn, whether it sent the message or only follows. Call it inside the lock.</summary>
    private AgentTask? Tracked(string chat, ChatTurn turn) => _tasks.LastOrDefault(t => t.Chat == chat && !t.Reported
        && (t.ClientId == turn.Place || t.Ended == null && t.Relay is { OwnsRunningTask: true } && turn.Running
            || turn.Sent.Split(' ', StringSplitOptions.RemoveEmptyEntries) is var sent && (sent.Contains(t.Id) || sent.Contains(t.ClientId))));

    private object? Shown(string chat, ChatTurn? turn)
    {
        if (turn == null) return null;
        AgentTask? tracked;
        lock (_gate) tracked = Tracked(chat, turn);
        var note = turn.Note.Length > 0 ? turn.Note : tracked?.Note ?? "";
        return new
        {
            state = !turn.Running ? Ending(turn.Problem) : note.Length > 0 ? Waiting(note) : "working",
            problem = turn.Problem, needs_user = turn.Running ? NeedsUserNow(note) : null, note = turn.Running && note == CodexAppServerBackend.NoProgress ? note : null, tracked_as = tracked?.Id
        };
    }

    private async Task<ToolResult> FollowAsync(string id, CancellationToken token)
    {
        var found = await OtherChatAsync(id, token);
        ChatTurn? turn;
        string app, title, folder, cwd = "";
        if (found is var (other, chat)) (app, turn, title, folder) = (other.App, await other.LatestAsync(chat, token), chat.Title, _worktrees.ProjectOf(chat.Folder));
        else if (await ThreadAsync(id, token) is var (codexApp, thread))
            (app, turn, title, cwd, folder) = (codexApp, CodexTurn(id, await TurnsAsync(codexApp, id, 1, token)), CodexThreads.Title(thread), Clean(thread.Str("cwd")), _worktrees.ProjectOf(Clean(thread.Str("cwd"))));
        else return UnknownChat;

        ToolResult Following(AgentTask task, bool already) => Answer(new
        {
            following = true, already_tracked = already, id = task.Id, app = task.App, chat = task.Title, project = task.Folder,
            chat_id = task.Chat, state = task.State, can_steer = task.CanSteer, can_stop = task.CanStop, limits = Limits(task), needs_user = NeedsUserNow(task.Note), note = task.Note == CodexAppServerBackend.NoProgress ? task.Note : null, task = Cut(task.Message),
            next = "Skyreach brings the result to this chat when it ends. Tell the user that you follow it and what needs them, then end your turn."
        });

        AgentTask started;
        Action? run = null;
        lock (_gate)
        {
            if (_closing) return new("Skyreach is closing.", true);
            var tracked = turn == null ? null : Tracked(id, turn);
            if (turn is not { Running: true })
            {
                // A task that Skyreach sent may be about to start.
                if (tracked == null && _tasks.LastOrDefault(t => t is { Ended: null, Followed: false, After: null, IsDraft: false } && t.Chat == id) is { } next) return Following(next, true);
                if (turn == null) return new("Nothing has been asked in this chat yet.", true);
                // This answer is the report.
                if (tracked != null) tracked.Reported = true;
            }
            else if (tracked is { Ended: null }) return Following(tracked, true);
            else if (_tasks.Count(t => t is { Ended: null, Followed: true }) >= MostRunning) return new($"Skyreach already follows {MostRunning} chats. Stop following one first.", true);
            started = new AgentTask(app, Guid.NewGuid().ToString("N")[..8], id, turn.Place, DateTime.UtcNow)
            {
                Title = title, Folder = folder, Message = turn.Message, Followed = true, Note = turn.Note,
                Place = _worktrees.Of(found?.Chat.Folder ?? cwd)?.Place
            };
            if (turn.Running)
            {
                if (found is { } at)
                {
                    var relay = OtherRelay(started, at.Agent);
                    run = () => _ = RunAsync(started, stop => relay.FollowAsync(at.Chat, turn.Place, stop));
                }
                else
                {
                    var relay = NewRelay(started);
                    run = () => _ = RunAsync(started, stop => relay.FollowAsync(id, turn.Place, stop));
                }
                Add(started);
            }
        }
        Save();
        if (run == null)
        {
            var cut = turn.Answer.Length > AgentReport.ResultLimit;
            return Answer(new
            {
                following = false, state = Ending(turn.Problem), problem = turn.Problem, chat = title, project = folder, task = Cut(turn.Message),
                result = cut ? turn.Answer[..AgentReport.ResultLimit] : turn.Answer, result_was_cut = cut,
                next = "It has already ended, so no report follows. Tell the user the result now."
            });
        }
        run();
        Changed?.Invoke();
        Log.Info($"Task {started.Id} follows a running turn in {started.App}");
        return Following(started, false);
    }

    /// <summary>Call it inside the lock.</summary>
    private void Add(AgentTask task)
    {
        _tasks.Add(task);
        // What is completed has nothing left to go on with.
        if (_tasks.Count > 80 && (_tasks.FirstOrDefault(t => t is { Reported: true, Ended: "completed" }) ?? _tasks.FirstOrDefault(t => t.Reported)) is { } old) _tasks.Remove(old);
    }

    private async Task<ToolResult> ReadProjectAsync(string project, CancellationToken token)
    {
        var folder = Clean(project);
        if (!await KnownAsync(folder, token)) return new(UnknownProject, true);
        var chats = await ChatsAsync("", folder, "", 15, token);
        return Answer(new { folder, readme = ProjectSummaries.Readme(folder), chats = chats.Take(20).Select(c => c.Title) });
    }

    private async Task<ToolResult> RememberAsync(string project, string summary, string language, CancellationToken token)
    {
        var folder = Clean(project);
        if (summary.Length is 0 or > AgentTools.SummaryLimit) return new($"Write a summary of at most {AgentTools.SummaryLimit} characters.", true);
        if (language.Length is 0 or > AgentTools.LanguageLimit) return new("Name the language that the project mainly uses, such as English.", true);
        if (!await KnownAsync(folder, token)) return new(UnknownProject, true);
        _summaries.Save(folder, summary.ReplaceLineEndings(" "), language.ReplaceLineEndings(" "));
        return new("Saved.");
    }

    private async Task<ToolResult> CreateAsync(string name, string parent, CancellationToken token)
    {
        if (name.Length is 0 or > 64 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.StartsWith('.') || name.EndsWith('.')
            || Reserved.Contains(name.Split('.')[0], StringComparer.OrdinalIgnoreCase))
            return new("This is not a valid folder name.", true);
        parent = Clean(parent);
        if (parent.Length == 0)
            parent = (await ProjectsAsync(token)).Select(p => p.Folder).Concat((await ChatsAsync("", "", "", 100, token)).Select(c => c.Folder))
                .Distinct(StringComparer.OrdinalIgnoreCase).Where(Directory.Exists).Select(f => Path.GetDirectoryName(f) ?? "").Where(f => f.Length > 0)
                .GroupBy(f => f, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key ?? "";
        if (parent.Length == 0) return new("Ask the user where to create it.", true);
        if (!Path.IsPathFullyQualified(parent) || parent.StartsWith(@"\\") || !Directory.Exists(parent)) return new("The parent has to be an existing folder on this PC.", true);
        var folder = Path.Combine(Path.GetFullPath(parent), name);
        if (await KnownAsync(folder, token)) return new($"This project already exists: {folder}", true);
        if (File.Exists(folder) || Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any())
            return new($"{folder} already exists and is not empty. The user can add it in Codex, or choose another name.", true);
        try { Directory.CreateDirectory(folder); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return new($"Windows could not create {folder}.", true); }
        await UseAsync(server => CodexProjects.EnsureAsync(server, new ChatProject(folder, name, "Codex"), token), token);
        lock (_gate) _created.Add(folder);
        Log.Info("Created a project folder for the user.");
        return new($"Created {folder}. It is empty. Use send_task with this project to start its first chat.");
    }

    private static readonly string[] Reserved = ["CON", "PRN", "AUX", "NUL", .. Enumerable.Range(1, 9).SelectMany(n => new[] { $"COM{n}", $"LPT{n}" })];
    // An older Codex has no projects, so nothing there lists a folder without chats.
    private readonly HashSet<string> _created = new(StringComparer.OrdinalIgnoreCase);
    private bool Created(string folder) { lock (_gate) return _created.Contains(folder); }

    // Sending

    /// <summary>The connection that created the chat also runs it. An app that is open lists it after its next start.</summary>
    private async Task<(string Chat, CodexAppServerBackend Relay)> StartCodexAsync(AgentTask task, string folder, string? projectId, string title, CancellationToken token)
    {
        var starter = TaskBackend(task);
        Action<ModelUse> used = use => Used(task, use);
        starter.Used += used;
        try
        {
            var chat = await starter.StartThreadAsync(folder, projectId, title, token);
            starter.Used -= used; // NewRelay listens from here on.
            return (chat, starter);
        }
        catch
        {
            await starter.DisposeAsync();
            throw;
        }
    }

    private CodexAppServerBackend NewRelay(AgentTask task, CodexAppServerBackend? started = null)
    {
        var relay = started ?? TaskBackend(task);
        relay.Run = task.Run;
        relay.Used += use => Used(task, use);
        relay.Notice += note => Note(task, note);
        relay.ResponseChanged += (activity, _) =>
        {
            Seen(task);
            Note(task, activity == CodexAppServerBackend.PausedElsewhere ? activity : "");
        };
        relay.RunsHere += () => { task.RanHere = true; Save(); };
        relay.Delivered += state => Delivered(task, state);
        task.Relay = relay;
        return relay;
    }

    private void Delivered(AgentTask task, Delivery state)
    {
        bool arrived;
        lock (_gate)
        {
            // Its message is in the chat now, so the saved copy goes.
            arrived = task.Ended == null && task.Delivery != Delivery.Active && state == Delivery.Active;
            if (task.Ended == null && task.Delivery != Delivery.Active) task.Delivery = state;
            task.Rejoined = false;
            // It still waits, so its beginning is yet to come.
            if (state == Delivery.Queued) task.SentBefore = false;
            if (arrived && task is { Followed: false, SentBefore: false }) task.Began = UtcNow;
        }
        if (arrived)
        {
            Save();
            if (!task.Answering && task.Selection.Length > 0)
                TaskNotice?.Invoke(new(task.Id, task.App, AppName(task.App), task.Label, TaskNoticeKind.Dispatched, Selection: task.Selection));
        }
        Changed?.Invoke();
    }

    /// <summary>Skyreach has found the turn of a task from before the last start.</summary>
    private void Seen(AgentTask task)
    {
        if (!task.Rejoined) return;
        task.Rejoined = false;
        Changed?.Invoke();
    }

    private void Note(AgentTask task, string note)
    {
        if (note == task.Note) return;
        task.Note = note;
        if (note.Length > 0) NeedsUser?.Invoke(task.Label, note);
        Changed?.Invoke();
    }

    private IOtherRelay OtherRelay(AgentTask task, IOtherAgent other)
    {
        var relay = other.NewRelay();
        relay.Run = task.Run;
        relay.Used += use => Used(task, use);
        relay.Note += note =>
        {
            Seen(task);
            Note(task, note);
        };
        relay.RunsHere += () => { task.RanHere = true; Save(); };
        relay.Placed += (chat, place) => { (task.Chat, task.ClientId) = (chat, place); Save(); };
        relay.Delivered += state => Delivered(task, state);
        task.Relay = relay;
        return relay;
    }

    private string AppName(string app) => app == TaskSchedule.Automatic ? Skyreach.Core.Localization.Localizer.T("Automatic")
        : _others.FirstOrDefault(o => o.App == app)?.Name
        ?? CodexAccounts.Of(app)?.Name
        ?? (app.StartsWith(CodexAccount.Prefix, StringComparison.Ordinal) ? $"Codex ({app[CodexAccount.Prefix.Length..]})" : "Codex");

    private void Describe(AgentTask task, JsonElement read) =>
        (task.Title, task.Folder) = (CodexThreads.Title(read.Prop("thread")), _worktrees.ProjectOf(Clean(read.Prop("thread").Str("cwd"))));

    /// <summary>What can be done about the work that runs in a chat, whoever started it.</summary>
    private sealed record Work(string App, string Chat, string? Task, bool CanSteer, bool CanStop, string? Limits, IReadOnlyList<string> Waiting);

    private Work At(string app, string chat, IOtherAgent? other)
    {
        lock (_gate)
        {
            var tasks = _tasks.Where(t => t.Ended == null && t.Chat == chat).ToList();
            var task = tasks.FirstOrDefault(t => t.Works && !t.Followed) ?? tasks.FirstOrDefault(t => t.Works);
            var canSteer = task?.CanSteer ?? other?.CanSteer(chat) == true;
            var canStop = task?.CanStop == true;
            return new(app, chat, task?.Id, canSteer, canStop, Limits(app, canSteer, canStop), tasks.Where(t => t != task && !t.Followed).Select(t => t.Id).ToList());
        }
    }

    private string? Limits(AgentTask task) => task is { Works: true } ? Limits(task.App, task.CanSteer, task.CanStop) : null;
    private string? Limits(string app, bool canSteer, bool canStop) => (canSteer, canStop) switch
    {
        (true, true) => null,
        (true, false) => $"Skyreach does not run this turn, so only the user can stop it, where {AppName(app)} runs it.",
        (false, true) => "This turn takes no further messages now.",
        _ => IsCodex(app) ? "Another app or a terminal runs this turn, with the permissions set there. It lets Skyreach only queue messages behind it. Only the user can stop it there."
            : $"This turn takes no messages from Skyreach now, and only the user can stop it, where {AppName(app)} runs it."
    };

    private static string Name(Delivery state) => state switch
    {
        Delivery.Sending => "sending", Delivery.Queued => "queued", Delivery.Active => "active",
        Delivery.NewTurn => "new_turn", Delivery.Unconfirmed => "unconfirmed", _ => "not_sent"
    };

    /// <summary>A busy chat got nothing. The agent decides what to do instead, so it gets every choice there is.</summary>
    private ToolResult Busy(Work work, string title, string folder)
    {
        List<string> choices = [];
        if (work.CanSteer)
            choices.Add((work.Task == null ? "read_chat with follow gives an id for steer_task" : $"steer_task with id {work.Task}") + ": adds this to the running work now. Best for a correction or change to that work.");
        if (work is { CanStop: true, Task: { } running }) choices.Add($"stop_task with id {running}, then send_task with the whole corrected task: when the running work is no longer wanted.");
        choices.Add("send_task to this chat with when \"queue\": starts after the current work. Until then it changes nothing there.");
        choices.Add("send_task with project for a new chat, or another chat, with when \"now\": runs beside it. Only for independent work that does not touch the same files.");
        return new(JsonSerializer.Serialize(new
        {
            delivery = Name(Delivery.NotSent), reason = BecameBusy + " Nothing was sent or queued.", app = work.App, chat = title, chat_id = work.Chat, project = folder,
            running_task = work.Task, waiting_tasks = work.Waiting.Count > 0 ? work.Waiting : null,
            can_steer = work.CanSteer, can_stop = work.CanStop, limits = work.Limits, choices, next = "Choose what fits the user's request yourself and do it now."
        }, Compact), true);
    }

    /// <summary>Call it inside the lock.</summary>
    private ToolResult? Refused(string chat, string folder, string message)
    {
        var running = _tasks.Where(t => t is { Ended: null, Followed: false }).ToList();
        if (running.FirstOrDefault(t => Asks(t, message) && (chat.Length > 0 ? t.Chat == chat : t.Folder.Equals(folder, StringComparison.OrdinalIgnoreCase))) is { } same)
            return new(same.IsDraft
                ? $"A draft for this task already exists. Its id is {same.Id}. Use steer_task to update or send it, or stop_task to cancel it."
                : $"This task was already sent. Its id is {same.Id}. Its delivery is {Name(same.Delivery)}.");
        if (chat.Length > 0 && _tasks.FirstOrDefault(t => t.Ended == null && t.Chat == chat && t.Added.Any(a => a.Text == message && a.State != Delivery.NotSent)) is { } has)
            return new($"This message was already added to task {has.Id}. It was not sent again. task_status shows how far it got.");
        return running.Count >= MostRunning ? new($"{MostRunning} tasks are running. Wait for one to finish or stop one.", true) : null;
    }

    /// <summary>
    /// Nothing in a message shows whether it goes on with interrupted work or asks for something new, so only the agent can say it. This checks
    /// what Skyreach does know. The same work can go on in a new chat of the same project. Call it inside the lock.
    /// </summary>
    private ToolResult? CannotContinue(string id, string chat, string folder, out AgentTask? earlier)
    {
        earlier = null;
        if (id.Length == 0) return null;
        if (_tasks.FirstOrDefault(t => t.Id == id) is not { } task) return new("Unknown task in continues. Nothing was sent. Use an id from task_status or from the report, or leave continues out.", true);
        // It may have been continued before, and that was interrupted as well.
        while (Continuation(task) is { } next) task = next;
        if (chat.Length == 0 && !task.Folder.Equals(folder, StringComparison.OrdinalIgnoreCase))
            return new($"Task {id} belongs to another project. Nothing was sent. Use continues only with project \"{task.Folder}\" or chat \"{task.Chat}\", or leave it out.", true);
        if (chat.Length > 0 && chat != task.Chat) return new($"Task {id} belongs to another chat. Nothing was sent. Use continues only with chat \"{task.Chat}\", or leave it out.", true);
        if (task.Ended == null) return new($"Task {task.Id} has not ended, so there is nothing to continue. Nothing was sent. To change it, use steer_task, or send_task without continues.", true);
        if (task.Ended is not ("failed" or "stopped" or Unverified)) return new($"Task {task.Id} was not interrupted: {task.Ended}. Nothing was sent. What the user wants now is new work, so leave continues out.", true);
        earlier = task;
        return null;
    }

    /// <summary>The task that goes on with this one. What a busy chat did not take does not count. Call it inside the lock.</summary>
    private AgentTask? Continuation(AgentTask task) => _tasks.LastOrDefault(t => t.Earlier == task && t.Problem != BecameBusy);
    private static IEnumerable<AgentTask> Before(AgentTask task)
    {
        for (var earlier = task.Earlier; earlier != null; earlier = earlier.Earlier) yield return earlier;
    }

    private async Task<ToolResult> SendAsync(string app, string chat, string project, string message, string when, string summary, string after, string continues, CancellationToken token, RunOf? scheduled = null, string dispatch = "", string notes = "", bool bypassDraft = false, string workload = "", ModelChoice? overrides = null, bool pc = false, string work = "", string sameWork = "")
    {
        summary = ClaudeSessions.Preview(summary);
        if (WrongApp(app) is { } wrong) return wrong;
        if (when is not ("" or AgentTools.Now or AgentTools.Queue)) return new($"when has to be \"{AgentTools.Now}\" or \"{AgentTools.Queue}\".", true);
        if (when == AgentTools.Queue && chat.Length == 0) return new($"Only an existing chat has something to wait for. Use when \"{AgentTools.Now}\" for a new chat.", true);
        if (dispatch is not ("" or AgentTools.DispatchImmediate or AgentTools.DispatchConfirm or AgentTools.DispatchBuffered))
            return new($"dispatch has to be \"{AgentTools.DispatchImmediate}\", \"{AgentTools.DispatchConfirm}\" or \"{AgentTools.DispatchBuffered}\".", true);
        if (notes.Length > AgentTools.NotesLimit) return new($"Write notes of at most {AgentTools.NotesLimit} characters.", true);
        if (work is not ("" or AgentTools.WorkEdit or AgentTools.WorkRead)) return new($"work has to be \"{AgentTools.WorkEdit}\" or \"{AgentTools.WorkRead}\".", true);
        if (after.Length > 0)
            lock (_gate)
                if (_tasks.FirstOrDefault(t => t.Id == after) is not { } first) return new("Unknown task in after. Use an id from task_status.", true);
                else if (first.Ended != null) return new($"Task {after} has already ended: {first.Ended}. Nothing was sent. If the user's condition is met, send this task without after.", true);
        // What waits for another task also waits for the chat it goes to. Nobody could decide about a busy chat then.
        var now = when != AgentTools.Queue && (after.Length == 0 || chat.Length == 0);
        var side = project.Equals(AgentTools.Side, StringComparison.OrdinalIgnoreCase);
        if (pc)
        {
            if (_denied || Desktop == null) return new(NoPc, true);
            if (side || app.Length > 0 && !IsCodex(app) || when == AgentTools.Queue)
                return new("Desktop verification needs a free Codex project chat. Use when now.", true);
            if (app.Length == 0 && chat.Length == 0) app = Codex;
        }
        if (side)
        {
            var targetApp = app.Length > 0 ? app : (SideApp.Length > 0 ? SideApp : Codex);
            if (!IsCodex(targetApp) && _others.All(o => o.App != targetApp))
                return new($"Skyreach does not support side chats with {targetApp}.", true);
            (app, project) = (targetApp, SideFolderFor(targetApp));
            Directory.CreateDirectory(project);
        }
        if (chat.Length > 0 == project.Length > 0) return new("Give either chat or project.", true);
        if (message.Length is 0 or > AgentTools.MessageLimit) return new($"Write a message of at most {AgentTools.MessageLimit} characters.", true);
        var folder = _worktrees.ProjectOf(Clean(project));
        var effectiveDispatch = ResolveDispatch(dispatch, side, after, continues, scheduled, bypassDraft);
        var isDraft = effectiveDispatch != AgentTools.DispatchImmediate;
        lock (_gate)
        {
            chat = ChatNow(continues, chat);
            if ((Refused(chat, folder, message) ?? CannotContinue(continues, chat, folder, out _) ?? CannotShare(sameWork, chat, folder)) is { } refused) return refused;
            // A next step needs the files that the one before it leaves.
            if (sameWork.Length == 0 && chat.Length == 0 && _tasks.FirstOrDefault(t => t.Id == after) is { } before && before.Folder.Equals(folder, StringComparison.OrdinalIgnoreCase)) sameWork = after;
        }
        if (await ReconcileAsync(continues, chat, folder, message, token) is { } there) return there;

        var id = Guid.NewGuid().ToString("N")[..8];
        var clientId = Guid.NewGuid().ToString();
        AgentTask task;
        var busy = false;
        var found = chat.Length > 0 ? await OtherChatAsync(chat, token) : null;
        if (found != null && !Directory.Exists(found.Value.Chat.Folder)) return new("The folder of this chat no longer exists.", true);
        if (found?.Chat.CannotContinue is { } closed) return new(closed, true);
        var other = found?.Agent;
        var selection = "";
        if (chat.Length == 0 && side)
        {
            other = _others.FirstOrDefault(o => o.App == app);
            if (other?.CannotStart(folder) is { } reason) return new(reason, true);
        }
        if (chat.Length == 0 && !side)
        {
            if (!await KnownAsync(folder, token)) return new(UnknownProject, true);
            if (app.Length == 0 && continues.Length == 0)
            {
                var demand = FiveHourDemand(message, workload.Length > 0 ? workload : dispatch, scheduled == null ? null : Schedules.Find(scheduled.Schedule));
                (app, selection) = await SelectAgentAsync(folder, demand, token);
                if (app.Length == 0) return new(selection, true);
            }
            else if (app.Length == 0) app = await LastAppAsync(folder, token);
            other = _others.FirstOrDefault(o => o.App == app);
            if (other?.CannotStart(folder) is { } reason) return new(reason, true);
        }
        var answering = after.Length == 0 && scheduled == null && !isDraft;
        if (other != null)
        {
            busy = found != null && other.Busy(chat);
            task = new AgentTask(other.App, id, chat, "", UtcNow)
            {
                Title = found?.Chat.Title ?? ClaudeSessions.Preview(message), Folder = found is { } its ? _worktrees.ProjectOf(its.Chat.Folder) : folder, Place = _worktrees.Of(found?.Chat.Folder ?? "")?.Place, Message = message, Now = now, Answering = answering, Summary = summary, After = Optional(after), Scheduled = scheduled,
                IsDraft = isDraft, DraftNotes = notes, Delivery = isDraft ? Delivery.NotSent : Delivery.Sending
            };
        }
        else if (chat.Length > 0)
        {
            if (await ThreadAsync(chat, token) is not var (codexApp, thread)) return UnknownChat;
            busy = (await TurnsAsync(codexApp, chat, 1, token)).FirstOrDefault() is { ValueKind: JsonValueKind.Object } last && Running(chat, last);
            task = new AgentTask(codexApp, id, chat, clientId, UtcNow)
            {
                Title = CodexThreads.Title(thread), Folder = _worktrees.ProjectOf(Clean(thread.Str("cwd"))), Place = _worktrees.Of(Clean(thread.Str("cwd")))?.Place, Message = message, Now = now, Answering = answering, Summary = summary, After = Optional(after), Scheduled = scheduled,
                IsDraft = isDraft, DraftNotes = notes, Delivery = isDraft ? Delivery.NotSent : Delivery.Sending
            };
        }
        else task = new AgentTask(app.Length > 0 ? app : Codex, id, "", clientId, UtcNow)
        {
            Title = ClaudeSessions.Preview(message), Folder = folder, Message = message, Now = now, Answering = answering, Summary = summary, After = Optional(after), Scheduled = scheduled,
            IsDraft = isDraft, DraftNotes = notes, Delivery = isDraft ? Delivery.NotSent : Delivery.Sending
        };
        if (pc && (!IsCodex(task.App) || IsOwn(task.Folder))) return new("Desktop verification is only available in Codex project chats.", true);
        (task.Pc, task.Read, task.Shares) = (pc, work == AgentTools.WorkRead, sameWork);
        task.Selection = selection;
        lock (_gate)
        {
            if (_closing) return new("Skyreach is closing.", true);
            // Another call may have sent something since the first look.
            if ((Refused(chat, task.Folder, message) ?? CannotContinue(continues, chat, task.Folder, out task.Earlier)) is { } refused) return refused;
            task.Overrides = Merge(task.Earlier?.Overrides ?? new(), overrides ?? new());
            if (chat.Length > 0 && after.Length == 0 && _tasks.Any(t => t.Chat == chat && t is { Pc: true, Ended: null, IsDraft: false, After: null, ResumeAt: null }))
                return new("A desktop verification task owns this chat. Wait for it to finish before sending another task.", true);
            busy |= chat.Length > 0 && _tasks.Any(t => t is { Ended: null, Followed: false, After: null, IsDraft: false } && t.Chat == chat);
            if (busy && pc && !now) return new("Desktop verification requires a free project chat.", true);
            if (after.Length > 0)
            {
                if (_tasks.FirstOrDefault(t => t.Id == after) is not { Ended: null })
                    return new($"Task {after} has just ended. Nothing was sent. Look at task_status, then send this task without after if the user's condition is met.", true);
                task.Delivery = Delivery.Queued;
            }
            if (effectiveDispatch == AgentTools.DispatchBuffered) SetCountdown(task);
            if (!busy || !now) Add(task);
            // The change now goes this way, so it is no longer missing.
            if (chat.Length > 0 && (!busy || !now) && !isDraft) foreach (var waiting in _tasks.Where(t => t.Chat == chat)) waiting.Added.RemoveAll(a => a.State == Delivery.NotSent);
        }
        if (busy && now)
        {
            Log.Info($"Nothing sent to a busy chat app={task.App} characters={message.Length}");
            return Busy(At(task.App, chat, other), task.Title, task.Folder);
        }
        Save();
        Log.Info($"Task {id} for another chat app={task.App} characters={message.Length} new={chat.Length == 0} busy={busy} when={(now ? AgentTools.Now : AgentTools.Queue)} dispatch={effectiveDispatch}");
        Changed?.Invoke();
        if (after.Length > 0)
            return new($"Task {id} is saved and waits for task {after}. Skyreach sends it by itself when that one is completed, also after a restart, and not when it fails or is stopped. " +
                "Do not send it again. stop_task cancels it. Tell the user in one sentence what follows after what, then end your turn.\n" + Details(task));
        if (isDraft)
        {
            if (effectiveDispatch == AgentTools.DispatchBuffered)
            {
                return new($"Task {id} for \"{task.Title}\" ({AppName(task.App)}) is held in a {CountdownSeconds}-second countdown buffer before starting. " + CountdownRule +
                    "Skyreach will launch it automatically when the countdown reaches 0 unless the user clicks Send now, cancels it, or adds a refinement (use steer_task to update it in place and reset the countdown, or stop_task to cancel). " +
                    "Tell the user briefly what will start and that they have a moment to add anything or cancel, then end your turn.\n" + Details(task));
            }
            return new($"Task {id} for \"{task.Title}\" ({AppName(task.App)}) is saved as a draft awaiting the user's confirmation. Nothing has been sent to {AppName(task.App)} yet. " +
                "The user can click Send on the task card directly (no extra chat turn needed), reply to refine it (update in place with steer_task), confirm verbally (dispatch with steer_task and dispatch \"immediate\"), or cancel it (stop_task). " +
                "Summarize the key points concisely and ask at most 1–2 focused clarifying questions if needed, then end your turn.\n" + Details(task));
        }
        if (scheduled != null)
        {
            // Nobody waits for an answer here. Whatever comes of it is reported.
            Schedules.Began(scheduled.Run, id);
            _ = RunAsync(task, stop => DeliverAsync(task, stop));
            return new($"Task {id} has started.");
        }
        return await LaunchAndSettleAsync(task, side, other, token);
    }

    /// <summary>The app that the project used last and that can start a chat there.</summary>
    private async Task<string> LastAppAsync(string folder, CancellationToken token) =>
        (await ChatsAsync("", folder, "", 1, token)).Select(c => c.App).FirstOrDefault(a => _others.FirstOrDefault(o => o.App == a)?.CannotStart(folder) == null) ?? Codex;

    /// <summary>What the agent needs to decide about this task and the ones beside it.</summary>
    private string Details(AgentTask task)
    {
        lock (_gate)
        {
            var beside = IsOwn(task.Folder) ? [] : _tasks.Where(t => t.Ended == null && t != task && t.Folder.Equals(task.Folder, StringComparison.OrdinalIgnoreCase)).Select(t => new
            {
                id = t.Id, chat = t.Title, chat_id = Optional(t.Chat), task = Short(t.Message), state = t.State, branch = Optional(t.Place?.Branch ?? ""), delivery = t.Followed ? null : Name(t.Delivery), can_steer = t.CanSteer, can_stop = t.CanStop
            }).ToList();
            return JsonSerializer.Serialize(new
            {
                id = task.Id, pc = task.Pc ? true : (bool?)null, app = AppName(task.App), selection_reason = Optional(task.Selection), chat_id = Optional(task.Chat), state = task.State, delivery = Name(task.Delivery), is_draft = task.IsDraft ? true : (bool?)null,
                dispatch_at = task.DispatchAt is { } sendAt ? Time(new DateTimeOffset(sendAt, TimeSpan.Zero)) : null, notes = Optional(task.DraftNotes),
                can_steer = task.CanSteer, can_stop = task.CanStop,
                limits = Limits(task), waits = WaitsFor(task), read_only = task.Read ? true : (bool?)null, worktree = task.Place is { IsOwn: true } place ? new { folder = place.Top, branch = place.Branch } : null, moved = Moved(task), resume_at = task.ResumeAt is { } at ? Time(new DateTimeOffset(at, TimeSpan.Zero)) : null,
                model = Optional(task.Run?.Label ?? ""), requested = task.Overrides.IsDefault ? null : task.Overrides, actual = task.Actual, model_note = Optional(task.ModelNote), also_running_in_this_project = beside.Count > 0 ? beside : null
            }, Compact);
        }
    }

    private static string? Moved(AgentTask task) => task.MovedFrom is not { } title ? null
        : $"The chat \"{title}\" was long and had rested, so its agent would have read all of it again. Skyreach started a new chat for this instead and gave it a note about the old one.";

    private static string Short(string text) => text.Length > 200 ? text[..200] + "…" : text;

    /// <summary>How long a tool call waits to hear what became of a message.</summary>
    internal static TimeSpan SettleWait = TimeSpan.FromSeconds(4);

    /// <summary>
    /// Wait a moment until it is known how far a task got. Returns the problem when it was not delivered, or perhaps not. Then this answer replaces
    /// the report. Everything else that ended meanwhile is still reported.
    /// </summary>
    private async Task<string?> SettleAsync(AgentTask task, Func<bool> settled, CancellationToken token)
    {
        var (raise, failed) = (false, (string?)null);
        var waited = false;
        try
        {
            for (var until = DateTime.UtcNow + SettleWait; task.Ended == null && !settled() && DateTime.UtcNow < until;) await Task.Delay(50, token);
            waited = true;
        }
        finally
        {
            lock (_gate)
            {
                task.Answering = false;
                if (task is { Ended: not null, Reported: false })
                {
                    if (waited && task.Delivery is Delivery.NotSent or Delivery.Unconfirmed) (failed, task.Reported) = (task.Problem ?? "", true);
                    else raise = true;
                }
            }
            if (failed != null) Save();
            if (raise) ReportReady?.Invoke();
        }
        return failed;
    }

    // Steering

    internal static TimeSpan SteerWait = TimeSpan.FromSeconds(5);

    /// <summary>Add a message to a task while it runs, or amend/dispatch a pre-dispatch draft. Nothing else happens to a running task when steering does not work: the agent decides what comes next.</summary>
    private async Task<ToolResult> SteerAsync(string id, string message, string summary, string notes, string dispatch, string app, ModelChoice overrides, CancellationToken token)
    {
        AgentTask? task;
        lock (_gate) task = _tasks.FirstOrDefault(t => t.Id == id);
        if (task == null) return new("Unknown task. Use an id from task_status.", true);
        if (task is { Ended: null, IsDraft: true } && await TrySteerDraftAsync(task, message, summary, notes, dispatch, app, overrides, token) is { } draftResult)
            return draftResult;
        if (!overrides.IsDefault) return new("Only pending drafts can change model or effort.", true);
        if (app.Length > 0) return new("Only a new project draft can change agent.", true);
        if (message.Length is 0 or > AgentTools.MessageLimit) return new($"Write a message of at most {AgentTools.MessageLimit} characters.", true);
        // It may have been sent only a moment ago.
        for (var until = DateTime.UtcNow + SteerWait; task is { Ended: null, Works: false } && DateTime.UtcNow < until;) await Task.Delay(100, token);
        if (task is { Ended: null, Works: false })
            return new($"Task {id} has not started yet, so there is nothing to steer. Nothing was added. " +
                (task.CanStop ? "Stop it with stop_task and send the corrected task again.\n" : "Look at task_status again in a moment.\n") + Details(task), true);

        var added = new Addition(message, ClaudeSessions.Preview(summary));
        lock (_gate)
        {
            if (task.Added.FirstOrDefault(a => a.Text == message && a.State != Delivery.NotSent) is { } same)
                return new($"This message was already added to task {id}. Its delivery is {Name(same.State)}. It was not sent again.");
            // Listed before it is sent, so nothing is forgotten when this call is cut short.
            if (!task.CanSteer) added.State = Delivery.NotSent;
            // The user has to see that a change is not in effect. A new try replaces the last one.
            if (task.Ended == null)
            {
                task.Added.RemoveAll(a => a.Text == message);
                task.Added.Add(added);
            }
        }
        Changed?.Invoke();
        if (added.State != Delivery.NotSent)
        {
            void Report(Delivery state)
            {
                lock (_gate) added.State = state;
                Changed?.Invoke();
            }
            try { await task.Relay!.SteerAsync(message, Report, token); }
            catch (Exception error) when (error is OperationCanceledException or IOException or AgentError or ClaudeError or ObjectDisposedException)
            {
                Log.Warning($"A message to task {id} has no receipt ({error.GetType().Name}).");
            }
        }
        Delivery state;
        lock (_gate)
        {
            // It may have left, and a receipt can still come.
            if (added.State == Delivery.Sending) added.State = Delivery.Unconfirmed;
            state = added.State;
        }
        Save();
        Changed?.Invoke();
        Log.Info($"Steering task {id} app={task.App} characters={message.Length} delivery={Name(state)}");
        var chat = $"task {id} (\"{task.Title}\")";
        return state switch
        {
            Delivery.Active => new($"Delivered to {chat}. The turn that is running has it. Skyreach brings the result to this chat later. Tell the user in one sentence, then end your turn.\n" + Steered()),
            Delivery.Queued => new($"{AppName(task.App)} accepted the message for {chat}. The running turn has not read it yet and takes it at its next step. " +
                "Tell the user that it is waiting there, not that it is in effect. Do not send it again.\n" + Steered()),
            Delivery.NewTurn => new($"The turn of {chat} had just ended, so the message started a new one in the same chat. Do not send it again. " +
                "The result of the task does not cover it. Call read_chat with follow to get the new turn's result too.\n" + Steered()),
            Delivery.Unconfirmed => new($"The message for {chat} was handed over, but nothing confirms that it arrived. Do not send it again, also not in another way. " +
                "task_status shows a late confirmation, and read_chat shows whether the chat has it. Tell the user that it is not certain.\n" + Steered(), true),
            _ when task.Ended != null => new($"Task {id} has already ended: {task.Ended}. Nothing was added. If the change is still needed, use send_task with chat {task.Chat} and when \"{AgentTools.Now}\".", true),
            _ => new($"Nothing was added to {chat}, and nothing was queued. {Limits(task) ?? "Its turn may just be ending."} Choose what fits: " +
                (task.CanStop ? "stop_task and then the whole corrected task with send_task; " : "") +
                $"send_task with chat {task.Chat} and when \"{AgentTools.Queue}\", which has no effect until the running work has ended; or, only for independent work that does not touch " +
                $"the same files, send_task to another or a new chat with when \"{AgentTools.Now}\". Do not start a second chat that corrects files the running one still changes.\n" + Steered(), true)
        };

        string Steered() => JsonSerializer.Serialize(new { id, chat_id = task.Chat, message_delivery = Name(state), state = task.State, can_steer = task.CanSteer, can_stop = task.CanStop }, Compact);
    }

    private async Task RunAsync(AgentTask task, Func<CancellationToken, Task<RelayResult>> work)
    {
        try { await FinishAsync(task, work); }
        // The next one looks at how this one ended.
        finally { task.Turn?.Dispose(); }
    }

    private async Task FinishAsync(AgentTask task, Func<CancellationToken, Task<RelayResult>> work)
    {
        RelayResult result;
        try { result = await Task.Run(() => work(task.Stop.Token)); }
        catch (OperationCanceledException) { result = new(false, "Stopped", "", Unsure: HandedOver()); }
        catch (Exception error)
        {
            Log.Warning($"Task {task.Id} failed ({error.GetType().Name}).");
            var known = error is CodexAppServerException or ClaudeError or AgentError;
            result = new(false, known ? error.Message : "Skyreach could not follow this task.", "", Unsure: !known && HandedOver());
        }
        // These agents get a message in one step that Skyreach cannot take back.
        bool HandedOver() => task is { Followed: false, Relay: not null } && !IsCodex(task.App) && task.Delivery != Delivery.Queued;
        // The saved ID lets the next start pick it up.
        if (_closing) return;
        if (result.Message.Length > 0) task.Message = result.Message;
        ((task.Result, task.Say), task.Problem) = (task.Followed ? (result.Answer, null) : TaskOutcome.Read(result.Answer), result.Error);
        // Codex names a new chat while it works.
        if (IsCodex(task.App) && task.Chat.Length > 0) try { Describe(task, await QueryAsync(task.App, "thread/read", new { threadId = task.Chat, includeTurns = false }, _shutdown.Token)); }
        catch (Exception error) when (error is CodexAppServerException or AgentError or OperationCanceledException or ObjectDisposedException) { }
        if (_closing) return;
        if (result.Error != null) task.Written = TaskOutcome.Read(task.Relay?.Written ?? "").Result;
        // The model call that was cut off may never be counted.
        if (task.Relay?.Tokens is { } tokens) task.Tokens = result.Error != null ? tokens with { AtLeast = true } : tokens;
        if (task.Followed && result.Error is TooLong or CodexAppServerBackend.TimedOut) task.Problem = "Skyreach stopped following this after a long time. It may still be running.";
        else if (!task.Followed && result is { Sent: false, Unsure: true })
            task.Problem = "It is not certain whether the message was delivered. Look into the chat before anything is sent again. " + result.Error;
        else if (!task.Followed && !result.Sent && result.Error != "Stopped" && result.Error != BecameBusy) task.Problem = "The message was not delivered. " + result.Error;
        else if (result is { Sent: true, Unsure: true }) task.Problem = result.Error + " The message was still waiting there, so it may never have been read.";
        task.Note = "";
        if (await TryHoldForLimitResetAsync(task, result)) return;
        bool report;
        List<AgentTask> next;
        lock (_gate)
        {
            // What was still in the queue when it was stopped has been taken back.
            var takenBack = result.Error == "Stopped" && task.Delivery == Delivery.Queued;
            task.Delivery = result.Unsure ? Delivery.Unconfirmed : result.Sent && !takenBack ? Delivery.Active : Delivery.NotSent;
            var ending = task.Followed && task.Stop.IsCancellationRequested ? "no longer followed" : Ending(result.Error);
            // Stopped by the user in this chat, who does not need a report about it. What ended by itself before that does need one.
            if (task.Stop.IsCancellationRequested && (task.Followed || ending != "completed" && result.Error != CodexAppServerBackend.NotStopped)) task.Reported = true;
            (task.EndedAt, task.Rejoined) = (UtcNow, false);
            task.Ended = ending;
            task.Settling = task.Scheduled != null;
            report = task is { Reported: false, Answering: false };
            next = SettleFollowUps(task);
        }
        // Saved before the task is, so a restart finds the result.
        EndRun(task);
        lock (_gate) task.Settling = false;
        Log.Info($"Task {task.Id} {task.Ended} delivery={Name(task.Delivery)} minutes={(DateTime.UtcNow - task.Created).TotalMinutes:F1} characters={result.Answer.Length}");
        if (Save()) StartFollowUps(next);
        Changed?.Invoke();
        if (task.Relay is { } relay) await relay.DisposeAsync();
        if (report) ReportReady?.Invoke();
    }

    /// <summary>False when Skyreach is closing. The next start then goes on from what was saved before.</summary>
    private bool Save()
    {
        lock (_gate)
        {
            if (_closing) return false;
            // First, so that what continues one of these always finds it.
            var kept = _tasks.Where(IsKept).ToLookup(t => IsDone(Newest(t.Id)!));
            var interrupted = kept[false].OrderByDescending(t => t.EndedAt).Take(KeptInterrupted).Concat(kept[true].OrderByDescending(t => t.EndedAt).Take(KeptDone)).ToList();
            // They hardly ever change, and their texts can be long.
            if (string.Join(' ', interrupted.Select(t => t.Id + (int)t.Delivery + IsDone(Newest(t.Id)!))) is var ids && ids != _savedInterrupted)
            {
                SavedFile.Write(_interruptedPath, interrupted.Select(t => new Interrupted(t.Id, t.App, t.Chat, t.Created, t.EndedAt!.Value, t.Ended!, t.Problem ?? "", t.Summary, t.Title, t.Folder,
                    IsDone(Newest(t.Id)!) ? "" : t.Message, IsDone(Newest(t.Id)!) ? "" : Written(t.Written ?? "", t.Result), Arrived(t)?.Id, t.Tokens, t.Scheduled, t.Delivery, Optional(t.ClientId), t.OldChat, t.MovedFrom, t.Overrides.IsDefault ? null : t.Overrides, t.Actual, t.Pc, t.Read, t.Place)).ToList());
                _savedInterrupted = ids;
            }
            SavedFile.Write(_path, _tasks.Where(t => !t.Reported && t.Here == null && (t.Chat.Length > 0 || !IsCodex(t.App) || t.After != null || t.ResumeAt != null || t.IsDraft || t.Ticket != null || t.Integrates.Length > 0)).Select(t =>
                new Saved(t.Id, t.Chat, t.ClientId, t.Created, t.RanHere, t.App, t.Followed, t.Summary, t.Title == ClaudeSessions.Preview(t.Message) ? "" : t.Title, t.Folder, t.After, t.After == null && t.ResumeAt == null && !t.IsDraft && (t.Followed || t.Delivery is Delivery.Active or Delivery.NewTurn) ? null : Optional(t.Message),
                    t.Added.Count == 0 ? null : t.Added.Where(a => a.Summary.Length > 0).Select(a => new SavedAddition(a.Summary, a.State)).ToList(), t.Run, Arrived(t)?.Id, t.Scheduled,
                    t.ResumeAt, t.ResumeCount, t.ImmediateLimitRetries, t.ResumeDelivered, t.IsPostResetRetry, t.ResumeAt != null ? t.Problem : null, t.ResumeAt != null ? t.Written : null, t.ResumeAt != null ? t.Tokens : null,
                    t.IsDraft, Optional(t.DraftNotes), t.OldChat, t.MovedFrom, Optional(t.Message.Length > 0 ? HashOf(t.Message) : t.Hash), Optional(t.Selection), t.Overrides.IsDefault ? null : t.Overrides, t.Actual, t.Pc,
                    t.Read, Optional(t.Shares), t.Place, t.Ticket != null, Optional(t.Integrates))).ToList());
            return true;
        }

        // What never arrived is not saved.
        static AgentTask? Arrived(AgentTask task) => Before(task).FirstOrDefault(t => t.Delivery != Delivery.NotSent);
        bool IsKept(AgentTask task)
        {
            return task is { Ended: "failed" or "stopped" or "completed" or Unverified, EndedAt: not null, Reported: true, Followed: false, Here: null, Chat.Length: > 0 } && task.Delivery != Delivery.NotSent;
        }
        static bool IsDone(AgentTask newest) => newest is { Ended: "completed", Reported: true };
    }

    private ToolResult Status()
    {
        lock (_gate)
        {
            var ended = _tasks.Where(t => t.Ended != null).OrderBy(t => t.EndedAt).TakeLast(10).ToHashSet();
            return Answer(new
            {
                tasks = _tasks.Where(t => t.Ended == null || ended.Contains(t)).Select(t => new
                {
                    id = t.Id, app = t.App, chat = t.Title, chat_id = Optional(t.Chat), earlier_chat_id = t.OldChat, project = t.Folder, state = t.State, delivery = t.Followed ? null : Name(t.Delivery),
                    read_only = t.Read ? true : (bool?)null, worktree = t.Place is { IsOwn: true } place ? new { folder = place.Top, branch = place.Branch } : null, integrates = Optional(t.Integrates),
                    selection_reason = Optional(t.Selection), last_progress = t.Ended is null or "completed" ? null : Optional(Tail(t.Written ?? "")), is_draft = t.IsDraft ? true : (bool?)null, dispatch_at = t.DispatchAt is { } sendAt ? Time(new DateTimeOffset(sendAt, TimeSpan.Zero)) : null, notes = Optional(t.DraftNotes),
                    can_steer = t.CanSteer, can_stop = t.CanStop, limits = Limits(t), sent_by_skyreach = !t.Followed, schedule = t.Scheduled?.Schedule, continues = t.Earlier?.Id, since = Ago(t.Created), summary = Optional(t.Summary), task = Short(t.Message),
                    resume_at = t.ResumeAt is { } at ? Time(new DateTimeOffset(at, TimeSpan.Zero)) : null, auto_resumes = t.ResumeCount > 0 ? t.ResumeCount : (int?)null,
                    added = t.Added.Count > 0 ? t.Added.Select(a => new { message = Short(FirstText(a.Text, a.Summary)), delivery = Name(a.State) }) : null,
                    step = Optional(StepOf(t)?.Text ?? ""), no_progress_minutes = StepOf(t)?.Stalled(DateTime.UtcNow) is { } quiet ? (int)quiet.TotalMinutes : (int?)null,
                    note = t.Note.Length > 0 ? t.Note : null, problem = t.Problem, model = Optional(t.Run?.Label ?? ""), requested = t.Overrides.IsDefault ? null : t.Overrides, actual = t.Actual, model_note = Optional(t.ModelNote)
                })
            });
        }
    }

    private static string Tail(string text) => text.Length > 200 ? "…" + text[^200..] : text;

    private async Task<ToolResult> StopAsync(string id, CancellationToken token)
    {
        AgentTask? task;
        lock (_gate) task = _tasks.FirstOrDefault(t => t.Id == id);
        if (task == null) return new("Unknown task.", true);
        if (task.Ended != null) return new($"This task already ended: {task.Ended}.");
        if (CancelDraft(task)) return new("Cancelled draft. Nothing was sent.");
        if (CancelFollowUp(task)) return new("Cancelled. Nothing was sent.");
        if (CancelWaitingResume(task)) return new("Cancelled auto-resume. The task will not continue automatically.");
        if (task.Here is { } here)
        {
            here.Stop();
            return new("Skyreach's chat is stopping it.");
        }
        if (task.Followed)
        {
            task.Reported = true;
            task.Stop.Cancel();
            Save();
            return new("Skyreach no longer follows this. The work in that chat goes on.");
        }
        if (task.Relay is { RunsElsewhere: true, OwnsRunningTask: false })
            return new($"{AppName(task.App)} runs this task. Only the user can stop it, in that chat in the app.", true);
        lock (_gate) task.Answering = true;
        task.Stop.Cancel();
        var problem = await SettleAsync(task, () => false, token);
        if (task.Ended == null) return new("Skyreach is stopping it. task_status shows when it has ended.");
        if (task.Ended == "completed") return new("This task had just ended by itself. Skyreach brings its result to this chat.");
        if (task.Problem == CodexAppServerBackend.NotStopped)
        {
            lock (_gate) task.Reported = true;
            Save();
            return new(task.Problem + " Skyreach no longer waits for it. Call read_chat with follow to get its result.", true);
        }
        return task.Delivery == Delivery.Unconfirmed || problem != null
            ? new("It was just being handed over, so it is not certain that it stopped. Look into the chat with read_chat before you send anything there.", true)
            : new("Stopped it." + (task.Next == null ? "" : " " + task.Next));
    }

    // Reporting

    /// <summary>The oldest result that Skyreach's chat has not received. Stays until <see cref="Reported"/>.</summary>
    public AgentReport? NextReport()
    {
        AgentTask? task;
        string? next;
        bool simple;
        var added = "";
        var summary = NextSummary(out var waits);
        if (summary != null) return summary;
        lock (_gate)
        {
            task = _tasks.FirstOrDefault(t => t is { Ended: not null, Reported: false, Answering: false, Settling: false } && !(waits && t.ForSummary));
            foreach (var addition in task?.Added ?? [])
                added += addition.State switch
                {
                    Delivery.Active => "\n\nAdded while it ran: ",
                    Delivery.NewTurn => "\n\nSent when it had just ended, so this result does not cover it: ",
                    Delivery.NotSent => null,
                    _ => "\n\nSent while it ran, but nothing confirms that it was read: "
                } is { } label ? label + FirstText(addition.Text, addition.Summary) : "";
            next = task?.Next;
            simple = task is { Ended: "completed", Followed: false, Problem: null, Next: null, ModelNote: "", Say: not null, Rejoined: false } && !IsApart(task)
                && task.Added.All(a => a.State == Delivery.Active) && (task.MovedFrom == null || task.MoveTold)
                && (task.Scheduled is not { } scheduled || Schedules.FindRun(scheduled.Run) is { Schedule.Paused: false });
        }
        return task == null ? NextQuestion() : AgentReport.Create(task.Id, task.Ended!, task.Title, task.Folder, task.Message + added, task.Result, task.Problem, task.Followed, task.Label, next, Optional(task.ModelNote), AppName(task.App),
            task is { Followed: false, Ended: "failed" or "stopped" or Unverified, Delivery: not Delivery.NotSent } ? task.Chat : "", About(task.Scheduled), Moved(task), simple ? task.Say : null, task.Chat, DisplayChoice(task), Apart(task));
    }

    public void Reported(string id)
    {
        List<string> runs = [];
        if (id.StartsWith(QuestionId, StringComparison.Ordinal)) runs.AddRange(id[QuestionId.Length..].Split(','));
        else
        {
            var ids = id.StartsWith(SummaryId, StringComparison.Ordinal) ? id[SummaryId.Length..].Split(',') : [id];
            lock (_gate)
                foreach (var task in _tasks.Where(t => ids.Contains(t.Id)))
                {
                    task.Reported = true;
                    if (task.Scheduled is { } scheduled) runs.Add(scheduled.Run);
                }
        }
        Save();
        if (runs.Count > 0) Schedules.Told(runs);
        Changed?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        List<IAgentRelay> relays;
        lock (_gate)
        {
            if (_closing) return;
            _closing = true;
            Desktop = null;
            relays = _tasks.Where(t => t.Ended == null).Select(t => t.Relay).OfType<IAgentRelay>().ToList();
        }
        _shutdown.Cancel();
        await Task.WhenAll(relays.Select(r => r.DisposeAsync().AsTask()));
        foreach (var pool in _codex.Values)
        {
            if (pool.Idle != null) await pool.Idle.DisposeAsync();
            await pool.Using.WaitAsync();
            await DropServerAsync(pool);
            pool.Using.Release();
        }
    }
}
