using System.Collections.Concurrent;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

/// <summary>The model and thinking level that the user chose for each app, as tasks use them.</summary>
public sealed partial class AgentTasks
{
    private sealed class ModelList
    {
        public readonly SemaphoreSlim Reading = new(1);
        public AgentModels? Models;
        public DateTime Read;
    }

    /// <summary>A tier follows a new version after this time at the latest.</summary>
    internal static TimeSpan ModelsKeep = TimeSpan.FromMinutes(10);
    /// <summary>For <see cref="Choose"/>: the side chats of Skyreach's own chat. Codex runs them.</summary>
    public const string SideChats = "side";
    private readonly ConcurrentDictionary<string, ModelList> _models = new();
    private readonly ConcurrentDictionary<string, ModelChoice> _choices = new();

    /// <summary>A new list of an app's models was read. Settings show the same models that tasks get. Can come from any thread.</summary>
    public event Action<string, AgentModels>? ModelsRead;

    /// <summary>Applies to the next task, also to one that already waits for another one.</summary>
    public void Choose(string app, ModelChoice choice) => _choices[app] = choice;
    internal ModelChoice Choice(string app) => _choices.GetValueOrDefault(app) ?? new();

    public async Task<AgentModels> ModelsAsync(string app, bool refresh, CancellationToken token)
    {
        var list = _models.GetOrAdd(app, _ => new());
        await list.Reading.WaitAsync(token);
        try
        {
            if (!refresh && list.Models is { } known && DateTime.UtcNow - list.Read < ModelsKeep) return known;
            var models = IsCodex(app) ? await AgentModels.ReadCodexAsync((method, parameters) => QueryAsync(app, method, parameters, token))
                : await (_others.FirstOrDefault(o => o.App == app) ?? throw new AgentError("Skyreach does not support this app.")).ModelsAsync(token);
            (list.Models, list.Read) = (models, DateTime.UtcNow);
            Log.Info($"Models of {app}: {models.Models.Count}, tiers: {string.Join(", ", models.Tiers.Select(t => $"{t.Key}={t.Value.Id}"))}");
            ModelsRead?.Invoke(app, models);
            return models;
        }
        finally { list.Reading.Release(); }
    }

    private static ModelChoice Merge(ModelChoice basis, ModelChoice patch)
    {
        static string Field(string value, string fallback) => value switch { "" => fallback, "default" => "", _ => value };
        return new(Field(patch.Model, basis.Model), Field(patch.Effort, basis.Effort));
    }

    private ModelChoice Effective(AgentTask task) =>
        Merge(Choice(IsOwn(task.Folder) ? SideChats : task.App), task.Overrides);

    private ModelChoice DisplayChoice(AgentTask task)
    {
        var choice = task.Run is { } run ? new ModelChoice(run.Name, run.Effort)
            : task.IsDraft || task.After != null || task.ResumeAt != null ? Effective(task) : new();
        if (task.Actual is not { } use) return choice;
        return new(use.Model.Length > 0 ? use.Model : choice.Model,
            use.Effort.Length > 0 ? use.Effort : use.Kept.Length > 0 ? "" : choice.Effort);
    }

    /// <summary>
    /// What this task has to run on, or null when nothing was chosen. Apps take an unknown model or level without an error and then use another one,
    /// so everything is checked with the app's own list first.
    /// </summary>
    private async Task ChooseModelAsync(AgentTask task, CancellationToken token)
    {
        task.Run = null;
        if (IsOwn(task.Folder) && task.Overrides.IsDefault)
        {
            await ChooseSideModelAsync(task, token);
            return;
        }
        var choice = Effective(task);
        if (choice.IsDefault) return;
        AgentModels models;
        try { models = await ModelsAsync(task.App, false, token); }
        catch (Exception error) when (error is AgentError or ClaudeError or CodexAppServerException or IOException or System.ComponentModel.Win32Exception)
        {
            throw new AgentError($"Skyreach could not check the model chosen for {AppName(task.App)}. {(error is AgentError or ClaudeError or CodexAppServerException ? error.Message : "")} " +
                "Nothing was sent. The user can choose Default in Skyreach's settings under Chat to go on without a choice.");
        }
        task.Run = models.Resolve(choice, AppName(task.App));
        // A level without a model has to fit the one that the chat has.
        if (IsCodex(task.App) && task.Chat.Length > 0 && Unfit(task, (await QueryAsync(task.App, "thread/read", new { threadId = task.Chat, includeTurns = false }, token)).Prop("thread").Str("model")) is { } problem)
            throw new AgentError(problem);
        Log.Info($"Task {task.Id} model={(task.Run.Model.Length > 0 ? task.Run.Model : "default")} effort={(task.Run.Effort.Length > 0 ? task.Run.Effort : "default")}");
    }

    /// <summary>
    /// A side chat only looks something up, so it gets a fast model. Any model can do that, so without the chosen one it works with what its agent is set to.
    /// </summary>
    private async Task ChooseSideModelAsync(AgentTask task, CancellationToken token)
    {
        if (!_choices.TryGetValue(SideChats, out var choice) || choice.IsDefault) return;
        try
        {
            var models = await ModelsAsync(task.App, false, token);
            // Without a level, Codex would take the user's own one, which can be a slow one or missing in this model.
            if (IsCodex(task.App) && choice.Effort.Length == 0 && models.Find(choice.Model) is { DefaultEffort.Length: > 0 } model && model.Efforts.Contains(model.DefaultEffort))
                choice = choice with { Effort = model.DefaultEffort };
            task.Run = models.Resolve(choice, AppName(task.App));
            Log.Info($"Side chat {task.Id} app={task.App} model={task.Run.Model} effort={task.Run.Effort}");
        }
        catch (Exception error) when (error is AgentError or ClaudeError or CodexAppServerException or IOException or System.ComponentModel.Win32Exception) { SideWithoutChoice(task, error); }
    }

    /// <summary>The turn ended before it began, because the account cannot use the chosen model.</summary>
    private bool ModelRefused(AgentTask task, RelayResult result)
    {
        if (task.Run is not { Id.Length: > 0 } run || result is not { Sent: true, Unsure: false, Answer: "", Error: { } error } || !string.IsNullOrEmpty(task.Relay?.Written)) return false;
        lock (_gate) if (task.Added.Any(a => a.State != Delivery.NotSent)) return false;
        return error.Contains(run.Id, StringComparison.OrdinalIgnoreCase) && error.Contains("model", StringComparison.OrdinalIgnoreCase)
            && new[] { "not supported", "not exist", "not available", "not found", "not have access" }.Any(t => error.Contains(t, StringComparison.OrdinalIgnoreCase));
    }

    private void SideWithoutChoice(AgentTask task, Exception error)
    {
        var name = AppName(task.App);
        Log.Warning($"Side chat {task.Id} uses {name}'s own model ({error.GetType().Name}).");
        (task.Run, task.ModelNote) = (null, "");
        // The user chose nothing here as long as it is what Skyreach starts with.
        if (_choices.GetValueOrDefault(SideChats) != DefaultSideModel)
            task.ModelNote = $"The model or thinking level that the user chose for side chats does not work in {name} now, so this one used what {name} is set to. The user can change it in Skyreach's settings under Chat.";
    }

    public static readonly ModelChoice DefaultSideModel = new(AgentModels.OfTier(AgentModels.Economy));

    private AgentModel? Listed(AgentTask task, string model) => _models.GetValueOrDefault(task.App)?.Models?.Models.FirstOrDefault(m => m.Id == model);

    private string? Unfit(AgentTask task, string model) => task.Run is not { Model.Length: 0, Effort: { Length: > 0 } effort } || model.Length == 0
        || Listed(task, model) is { } listed && listed.Efforts.Contains(effort) ? null
        : $"This chat runs on {Listed(task, model)?.Name ?? model}, and {AppName(task.App)} does not list the chosen thinking level {effort} for it. Nothing was sent. " +
          "The user can choose another level, or a model together with it, in Skyreach's settings under Chat.";

    private static bool SameModelId(string wanted, string actual)
    {
        if (wanted.Length == 0) return true;
        if (actual.Length == 0) return false;
        if (string.Equals(wanted, actual, StringComparison.OrdinalIgnoreCase)) return true;
        if (actual.StartsWith(wanted, StringComparison.OrdinalIgnoreCase) || wanted.StartsWith(actual, StringComparison.OrdinalIgnoreCase)) return true;
        static string Bare(string id) => id.LastIndexOf('/') is >= 0 and var i ? id[(i + 1)..] : id;
        var (w, a) = (Bare(wanted), Bare(actual));
        return w.Length > 0 && a.Length > 0 && (string.Equals(w, a, StringComparison.OrdinalIgnoreCase)
            || a.StartsWith(w, StringComparison.OrdinalIgnoreCase) || w.StartsWith(a, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Compare what the app says it uses with the choice. A difference is always told, never hidden.</summary>
    private void Used(AgentTask task, ModelUse use)
    {
        task.Actual = use;
        if (task.Run is not { } run)
        {
            Changed?.Invoke();
            return;
        }
        var sameModel = SameModelId(run.Id, use.Model);
        var sameEffort = run.Effort.Length == 0 || use.Effort == run.Effort || use is { Effort.Length: 0, Kept.Length: 0 };
        // Claude Code does not tell the level, and lowers one that the model lacks.
        if (run is { Id.Length: 0, Effort.Length: > 0 } && use is { Effort.Length: 0, Model.Length: > 0, Kept.Length: 0 } && Listed(task, use.Model)?.Efforts.Contains(run.Effort) == false) sameEffort = false;
        var note = "";
        if (!sameModel || !sameEffort)
        {
            var used = string.Join(" · ", new[] { use.Model.Length == 0 ? "" : Listed(task, use.Model)?.Name ?? use.Model, use.Effort }.Where(t => t.Length > 0));
            var reason = use.Kept.Length > 0 ? use.Kept : use.Model.Length == 0 ? $"{AppName(task.App)} did not say which model it used."
                : !sameModel ? $"{AppName(task.App)} used another model than Skyreach asked for." : $"The model of this chat does not have the chosen thinking level, so {AppName(task.App)} used another one.";
            note = $"The model choice was not confirmed for this task. {reason} Chosen: {run.Label}. " + (used.Length > 0 ? $"The chat uses: {used}." : "");
            note = note.Trim();
            Log.Warning($"Task {task.Id} does not use the chosen model app={task.App} chosen={run.Id} {run.Effort} used={use.Model} {use.Effort}");
        }
        task.ModelNote = note;
        Changed?.Invoke();
    }
}
