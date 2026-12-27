using Avalonia.Threading;
using Skyreach.Core.Chat;
using Skyreach.Core.Diagnostics;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>Brings the results of tasks in other chats back into the open chat.</summary>
public sealed partial class OverlayViewModel
{
    private static readonly TimeSpan ReportRetry = TimeSpan.FromSeconds(2);
    private const int ReportAttempts = 3;
    // The question on the screen is not something the user said now, such as the result of a task.
    private bool _isReport;
    private AgentReport? _sendingReport;
    private int _reportFailures;
    private bool _reportWaits;

    private void WireAgentTasks()
    {
        static void Post(Action action) => Dispatcher.UIThread.Post(action);
        _host.Agents.Sending += title => Post(() =>
        {
            if (!_stopping && !_ignored && IsReplyPending) ReplyActivity = T("Sending a task to {0}…", Shorten(title));
        });
        _host.Agents.NeedsUser += (_, _) => Post(OnTaskNeedsUser);
        _host.Agents.TaskNotice += notice => Post(() => OnTaskNotice(notice));
        _host.Agents.Changed += () => Post(RefreshTasks);
        _host.Agents.ReportReady += () => Post(DeliverReport);
    }

    private string? _taskNoticeId;
    private string? _taskNoticeText;

    /// <summary>Shows a brief local notice (and optional speech) for auto-resume events without invoking the main chat model.</summary>
    internal void OnTaskNotice(TaskNotice notice)
    {
        var now = DateTime.UtcNow;
        var message = FormatTaskNotice(notice, now);
        RefreshTasks();
        _taskNoticeId = notice.TaskId;
        _taskNoticeText = message;
        if (!CanContinue) ChatNotice = message;
        else SetStatus(message);
        _announceUntil = now + TimeSpan.FromSeconds(10);
        RevealRequested?.Invoke();
        if (!IsBusy && !UserIsTalking)
        {
            if (_host.PlayingBackend == "codex" && _host.Chat is ICodexVoiceChat) _host.Voice.ReadCodexHint(message);
            else if (_host.UsesLocalVoice) _host.Voice.Announce(message);
        }
        if (!IsBusy) AutoHideRequested?.Invoke(10_000);
    }

    private void ClearTaskNotice(string taskId)
    {
        if (_taskNoticeId != taskId) return;
        if (ChatNotice == _taskNoticeText) ChatNotice = "";
        _taskNoticeId = _taskNoticeText = null;
    }

    internal static string FormatTaskNotice(TaskNotice notice, DateTime now)
    {
        var label = Shorten(notice.Label);
        if (notice.Kind == TaskNoticeKind.Dispatched)
            return T("Sent “{0}” to {1}. {2}", label, notice.AppName, notice.Selection);
        if (notice.Kind == TaskNoticeKind.Resumed)
            return T("Resumed “{0}” in {1} after the usage limit reset.", label, notice.AppName);
        var at = notice.ResumeAt is { } resumeAt ? When(new DateTimeOffset(resumeAt, TimeSpan.Zero), now) : T("soon");
        var left = notice.ResumeAt is { } target && target > now ? Countdown(target - now) : T("< 1m");
        return T(notice.Retry > 0
            ? "{0} is still at its usage limit on “{1}”. Will retry automatically at {2} (in {3}) unless you cancel."
            : "{0} hit its usage limit on “{1}”. Will resume automatically at {2} (in {3}) unless you cancel.",
            notice.AppName, label, at, left);
    }

    private static string Shorten(string title) => title.Length > 40 ? title[..40] + "…" : title;

    /// <summary>Wait for a moment when a new question interrupts neither the user nor a reply.</summary>
    internal void DeliverReport()
    {
        if (_sendingReport != null || _host.Agents.NextReport() is not { } report) return;
        if (Session == null || IsBusy || _stopping || UserIsTalking || FollowUp != null
            || _afterReply.Count > 0 || AwaitingVoice)
        {
            TryReportLater(ReportRetry);
            return;
        }
        Deliver(report);
    }

    internal void Deliver(AgentReport report)
    {
        if (report.Say is { } say)
        {
            Tell(report, say);
            return;
        }
        Log.Info($"Bringing back the result of task {report.Id}");
        _sendingReport = report;
        RevealRequested?.Invoke();
        StartReply(new ChatRequest(Session!.Id, report.Text, []) { Report = true });
    }

    // Results that the agent of this chat has not seen. They go along with the next message.
    private readonly List<string> _told = [];
    private int _tellsWith;
    // Schedules can bring many while nobody writes.
    private const int MostTold = 8;

    /// <summary>Show and read a simple result without asking the agent, which would have to read the whole chat for one sentence.</summary>
    private void Tell(AgentReport report, string say)
    {
        Log.Info($"Telling the result of task {report.Id} without the agent");
        RevealRequested?.Invoke();
        ClosePanels();
        InterruptObservation();
        _steeredFrom = null;
        NextReply();
        ShowQuestion(new ChatRequest(_chatId, report.Text, []) { Report = true }, answered: true);
        ReplyText = say;
        // Codex reads replies from its own chat, and this one is not there.
        if (_readCodexReply) _host.Voice.ReadCodexHint(say);
        else if (_readLocalReply) _host.Voice.Update(say, final: true);
        _readLocalReply = _readCodexReply = false;
        _told.Add(report.News);
        _host.Agents.Reported(report.Id);
        if (!IsReading)
        {
            PetCelebrated?.Invoke("done");
            AutoHideRequested?.Invoke(8_000);
        }
        TryReportLater(ReportRetry);
    }

    private ChatRequest WithNews(ChatRequest request)
    {
        _tellsWith = _told.Count;
        return _told.Count == 0 ? request : request with { Handover = string.Join("\n\n", new[] { request.Handover, AgentReport.Told(_told.TakeLast(MostTold)) }.Where(t => t is { Length: > 0 })) };
    }

    /// <summary>The agent has the message, and what went along with it.</summary>
    private void OnNewsDelivered()
    {
        _told.RemoveRange(0, Math.Min(_tellsWith, _told.Count));
        _tellsWith = 0;
    }

    private void TryReportLater(TimeSpan delay)
    {
        if (_reportWaits) return;
        _reportWaits = true;
        DispatcherTimer.RunOnce(() =>
        {
            _reportWaits = false;
            DeliverReport();
        }, delay);
    }

    private void OnReportSent(bool success)
    {
        if (_sendingReport is not { } report) return;
        _sendingReport = null;
        if (success || _stopping || ++_reportFailures >= ReportAttempts)
        {
            _reportFailures = 0;
            _host.Agents.Reported(report.Id);
            if (!success && !_stopping) ShowError(T("Could not bring back a result: {0}", AgentReport.Visible(report.Text)), 8_000, explain: false);
        }
        // There may be another one, or this one again.
        TryReportLater(success ? ReportRetry : ReportRetry * 10);
    }
}
