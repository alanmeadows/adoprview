using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using GitHub.Copilot;

#pragma warning disable GHCP001

namespace AdoPrView;

internal sealed record MergeOrderCandidate(string Id, string Key, string Head, string Common, string Strategy, bool Assumed);
internal sealed record MergeOrderHint(string First, string Second, int SharedPaths, bool FirstIsAncestor, bool SecondIsAncestor);
internal sealed record MergeOrderProgress(Guid RunId, string Stage, int Verified, int Total, int Trials, string? Base,
    int GoTimeoutMinutes, string? GitOnlyReason = null, int Simulated = 0, int SourceIndex = 0, int SourceCount = 0, int? PrId = null);
internal sealed record MergeOrderRow(string Key, string Status, string Detail, string? Strategy = null, bool Assumed = false,
    int? ConflictAfterStep = null, string[]? BlockedBy = null, string? TargetStatus = null);
internal sealed record MergeOrderResult(Guid RunId, string Status, string Detail, string Planner, string? Base,
    string[] Order, MergeOrderRow[] Rows, string? GitOnlyReason = null, string? PlannerReason = null, bool Shortened = false);
internal sealed record MergeOrderPlan(string Planner, string[] Order, string? GitOnlyReason, string? PlannerReason, bool GoStarted);

internal sealed class MergeOrderToolsException() : InvalidOperationException("Copilot did not confirm an empty tool inventory.");

internal sealed class MergeOrderModel : IAsyncDisposable
{
    readonly ExplainModel _runtime = new(Path.Combine(SettingsStore.Dir, "MergeOrder", "runtime"));
    internal static readonly JsonElement Schema = JsonSerializer.SerializeToElement(new
    {
        type = "object", additionalProperties = false, required = new[] { "order" },
        properties = new { order = new { type = "array", items = new { type = "string" } } },
    });

    internal async Task<string> ProposeAsync(string scratch, string[] ids, MergeOrderHint[] hints, CancellationToken ct)
    {
        var config = ExplainModel.RestrictedSession(scratch, []);
        config.ClientName = "adoprview-merge-order";
        config.Streaming = false;
        config.AvailableTools = [];
        config.SystemMessage = new()
        {
            Mode = SystemMessageMode.Replace,
            Content = "Propose a PR merge order from opaque IDs and structural hints only. Put ancestors before descendants. " +
                "Use shared-path counts as soft conflict hints, not as proof of dependencies or a conflict-free merge. " +
                "The host independently simulates and validates each step. Return only the exact permutation as JSON.",
        };
        var client = await _runtime.ClientAsync(ct);
        await using var session = await client.CreateSessionAsync(config, ct);
        var metadata = await session.Rpc.Tools.GetCurrentMetadataAsync(ct);
        if (metadata.Tools is null || metadata.Tools.Any())
            throw new MergeOrderToolsException();
        var response = await session.SendAndWaitAsync(new MessageOptions
        {
            Prompt = JsonSerializer.Serialize(new { ids, hints }, Bridge.Json), ResponseSchema = Schema,
        }, TimeSpan.FromSeconds(25), ct);
        return response?.Data.Content ?? "";
    }

    public ValueTask DisposeAsync() => _runtime.DisposeAsync();

    internal static string[]? ParseOrder(string content, string[] ids)
    {
        if (content.Length > 4096) return null;
        try
        {
            using var obj = JsonDocument.Parse(content, new JsonDocumentOptions { MaxDepth = 4 });
            if (obj.RootElement.ValueKind != JsonValueKind.Object || obj.RootElement.EnumerateObject().Count() != 1 ||
                !obj.RootElement.TryGetProperty("order", out var order) || order.ValueKind != JsonValueKind.Array ||
                order.GetArrayLength() != ids.Length || order.EnumerateArray().Any(p => p.ValueKind != JsonValueKind.String))
                return null;
            var result = order.EnumerateArray().Select(x => x.GetString()!).ToArray();
            return result.Distinct(StringComparer.Ordinal).Count() == ids.Length &&
                result.ToHashSet(StringComparer.Ordinal).SetEquals(ids) ? result : null;
        }
        catch (JsonException) { return null; }
    }
}

internal sealed class MergeOrderService(PrService prs, Action<string> diagnostic) : IAsyncDisposable
{
    const int MaxModelHints = 512;

    // Pinning and fetching grow with the selection; ancestry checks grow with pairs.
    // CancelAfter accepts at most uint.MaxValue - 1 milliseconds.
    static TimeSpan StageBudget(int minutes, int count, bool pairwise = false)
    {
        var scale = Math.Max(1, (double)count / AppSettings.DefaultMergeOrderRunSize);
        return TimeSpan.FromMilliseconds(Math.Min(uint.MaxValue - 1, minutes * 60_000 * (pairwise ? scale * scale : scale)));
    }

    readonly object _gate = new();
    readonly MergeOrderModel _model = new();
    CancellationTokenSource? _cancel;
    Task<MergeOrderResult>? _running;
    Guid _id;
    bool _closed;
    internal Task<MergeOrderResult> Start(MergeOrderRequest request, AppSettings settings, Action<MergeOrderProgress> progress)
    {
        if (!settings.MergeOrderAllowValidation)
            throw new InvalidOperationException("Enable Run Go vet on the configured host in Settings > Analyze merge order.");
        var fallback = settings.MergeOrderFallbackStrategy;
        if (!AppSettings.ValidMergeOrderStrategy(fallback))
            throw new InvalidOperationException("Choose squash or no-fast-forward in Settings > Analyze merge order.");
        var host = settings.FixHost();
        var timeoutMinutes = settings.MergeOrderGoTimeoutMinutes;
        var (selection, candidates) = prs.SelectMergeOrder(request);
        lock (_gate)
        {
            if (_closed || _running is { IsCompleted: false })
                throw new InvalidOperationException("Wait for the current analysis and its cleanup to finish before starting another.");
            _cancel?.Dispose();
            var cancel = _cancel = new();
            _id = request.RunId;
            _running = Task.Run(() => RunAsync(request, selection, candidates, host, fallback, timeoutMinutes, progress, cancel.Token));
            return _running;
        }
    }

    internal void Cancel(Guid id)
    {
        lock (_gate)
            if (id == _id && _running is { IsCompleted: false }) _cancel?.Cancel();
    }

    async Task<MergeOrderResult> RunAsync(MergeOrderRequest request, MergeOrderSelection selection, PrView[] prsForRun,
        (string Backend, string? Distro) host, string fallback, int timeoutMinutes, Action<MergeOrderProgress> progress, CancellationToken cancel)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(StageBudget(8, prsForRun.Length));
        var ct = deadline.Token;
        var rows = new Dictionary<string, MergeOrderRow>(StringComparer.Ordinal);
        var omitted = new HashSet<string>(StringComparer.Ordinal);
        var order = Array.Empty<string>();
        var planner = "notRun";
        string? plannerReason = null;
        string? gitOnlyReason = null;
        string? @base = null;
        var directory = Path.Combine(SettingsStore.Dir, "MergeOrder", "runs", Guid.NewGuid().ToString("N"));
        var gitDirectory = Path.Combine(directory, "git");
        var scratch = Path.Combine(directory, "model");
        var validatorDirectory = Path.Combine(directory, "validator");
        var git = new MergeOrderGit(gitDirectory);
        var validator = new MergeOrderLocal(git, validatorDirectory, host, timeoutMinutes: timeoutMinutes);

        void Progress(string stage, int verified = 0, int trials = 0, int simulated = 0) =>
            progress(new(request.RunId, stage, verified, selection.Members.Length, trials, @base, timeoutMinutes, gitOnlyReason, simulated));
        MergeOrderResult Result(string status, string detail) => new(request.RunId, status, detail, planner, @base,
            status == "complete" ? order.Where(k => !omitted.Contains(k)).ToArray() : [],
            selection.Members.Where(p => !omitted.Contains(p.Key)).Select(p => rows.GetValueOrDefault(p.Key) ??
                new(p.Key, "notChecked", "Not checked in this analysis.")).ToArray(), gitOnlyReason, plannerReason, order.Any(omitted.Contains));

        try
        {
            Progress("pinning");
            var adapters = new Dictionary<string, (PrView Pr, PinnedPr Pin)>(StringComparer.Ordinal);
            foreach (var (pr, member) in prsForRun.Zip(selection.Members))
            {
                ct.ThrowIfCancellationRequested();
                PinnedPr pin;
                try { pin = await prs.ReadMergeOrderPinAsync(pr, ct); }
                catch (PrNoLongerEligibleException) { omitted.Add(pr.Key); continue; }
                catch (InvalidOperationException) { return Result("stale", "ADO could not confirm a current PR revision. Refresh and rerun."); }
                catch (Exception ex) when (IsPinFailure(ex))
                {
                    rows[pr.Key] = new(pr.Key, "unverified", "Could not pin the PR's current iteration or branch revisions.");
                    continue;
                }
                if (!Matches(member, pin) || (@base is not null && pin.Revision.TargetCommit != @base))
                    return Result("stale", "The selected PR revisions changed. Refresh Needs Human and rerun.");
                @base = pin.Revision.TargetCommit;
                adapters[pr.Key] = (pr, pin);
                if (pin.Fork) rows[pr.Key] = new(pr.Key, "unverified", "The PR is from a fork; its source was not fetched.");
            }
            if (@base is null) return Result("unavailable", "No current target revision could be pinned. Refresh Needs Human and retry.");
            if (adapters.Values.All(p => p.Pin.Fork)) return Result("unavailable", "No non-fork PRs could be pinned.");
            var remote = await prs.ReadMergeOrderRemoteAsync(adapters.Values.First().Pr, selection.Group, ct);
            Directory.CreateDirectory(gitDirectory);
            Directory.CreateDirectory(scratch);
            await git.InitAsync(ct);
            Progress("fetchingTarget");
            if (!await git.FetchAsync(remote.Url, remote.Authorization, @base, 0, ct))
                return Result("unavailable", "Git could not fetch the exact target commit from the checked Azure DevOps remote.");

            var candidates = new List<MergeOrderCandidate>();
            var sourceCount = adapters.Values.Count(p => !p.Pin.Fork);
            var sourceIndex = 0;
            foreach (var (key, (pr, pin)) in adapters)
            {
                if (pin.Fork) continue;
                var revision = pin.Revision;
                var assumed = pin.Strategy.Length == 0;
                var strategy = assumed ? fallback : pin.Strategy;
                sourceIndex++;
                progress(new(request.RunId, "fetchingSource", 0, selection.Members.Length, 0, @base, timeoutMinutes,
                    SourceIndex: sourceIndex, SourceCount: sourceCount, PrId: pr.Id));
                if (!await git.FetchAsync(remote.Url, remote.Authorization, revision.SourceCommit, sourceIndex, ct))
                {
                    rows[key] = new(key, "unverified", "Git could not fetch the exact pinned source commit.", strategy, assumed);
                    continue;
                }
                if (!AppSettings.ValidMergeOrderStrategy(strategy))
                    rows[key] = new(key, "unverified", "The captured Azure DevOps strategy is unsupported locally.", strategy, assumed);
                candidates.Add(new($"p{candidates.Count + 1}", key, revision.SourceCommit, revision.BaseCommit, strategy, assumed));
            }
            // Setup, planning, each Git trial, each Go tree and final pin verification have independent budgets.
            deadline.CancelAfter(Timeout.InfiniteTimeSpan);
            ct.ThrowIfCancellationRequested();
            Progress("planning");
            var outcome = await PlanAndTrialAsync(@base, [.. candidates], rows, git, validator,
                (ids, hints, token) => _model.ProposeAsync(scratch, ids, hints, token),
                (verified, simulated, trials) => Progress("trial", verified, trials, simulated), diagnostic, ct,
                reason =>
                {
                    gitOnlyReason = reason;
                    Progress("gitOnly", rows.Values.Count(row => row.Status == "passed"),
                        simulated: rows.Values.Count(row => row.Status is "passed" or "gitOnly"));
                }, stage => Progress(stage, rows.Values.Count(row => row.Status == "passed"),
                    simulated: rows.Values.Count(row => row.Status == "passed")));
            planner = outcome.Planner;
            plannerReason = outcome.PlannerReason;
            order = outcome.Order;
            gitOnlyReason = outcome.GitOnlyReason;
            ct.ThrowIfCancellationRequested();
            deadline.CancelAfter(StageBudget(2, prsForRun.Length));
            Progress("verifying", order.Count(key => rows[key].Status == "passed"), simulated: order.Length);
            try { await prs.VerifyMergeOrderDefaultBranchAsync(selection.Group, ct); }
            catch (Exception ex) when (IsPinFailure(ex))
            { return Result("stale", "The repository's default branch could not be reverified. Refresh and rerun."); }
            try
            {
                prs.CheckMergeOrderMembers(request, selection, omitted);
                foreach (var (pr, pin) in adapters.Values)
                {
                    if (omitted.Contains(pr.Key)) continue;
                    PinnedPr fresh;
                    try { fresh = await prs.ReadMergeOrderPinAsync(pr, ct); }
                    catch (PrNoLongerEligibleException) { omitted.Add(pr.Key); continue; }
                    if (!SamePin(pin, fresh)) return Result("stale", "A pinned PR or target changed during analysis. Refresh and rerun.");
                }
                prs.CheckMergeOrderMembers(request, selection, omitted);
            }
            catch (Exception ex) when (IsPinFailure(ex)) { return Result("stale", "The pinned inputs could not be reverified. Refresh and rerun."); }
            ct.ThrowIfCancellationRequested();
            return Result("complete", !outcome.GoStarted ? "Copilot and Go validation skipped."
                : gitOnlyReason is not null ? "Go vet not verified: " + gitOnlyReason
                : "Local simulation on pinned commits, not Azure DevOps approval.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return cancel.IsCancellationRequested ? Result("cancelled", "Analysis cancelled; no ranks were applied.")
                : Result("unavailable", "The analysis reached its time limit before inputs could be reverified. No ranks were applied.");
        }
        catch (Exception ex) when (IsPinFailure(ex) || ex is Win32Exception)
        {
            diagnostic(ex.GetType().Name);
            return Result("unavailable", ex is IOException or InvalidOperationException or InvalidDataException ? ex.Message : "Could not start an analysis prerequisite.");
        }
        finally
        {
            if (!validator.CleanupUnconfirmed) await MergeOrderGit.DeleteOwnedDirectoryAsync(directory);
        }
    }

    static bool IsPinFailure(Exception ex) => ex is AdoException or IOException or InvalidDataException or InvalidOperationException or
        HttpRequestException or JsonException or ArgumentException;

    static bool Matches(MergeOrderMember member, PinnedPr pin) =>
        member.Target == pin.Revision.TargetRef && "refs/heads/" + member.Source == pin.Revision.SourceRef &&
        SameSha(member.Head, pin.Revision.SourceCommit) && SameSha(member.Base, pin.Revision.TargetCommit) &&
        member.Iteration == pin.Revision.Iteration && (member.Strategy ?? "") == pin.Strategy;

    static bool SameSha(string? a, string b) => a is not null && a.Equals(b, StringComparison.OrdinalIgnoreCase);
    static bool SamePin(PinnedPr a, PinnedPr b) => a.Fork == b.Fork && a.Strategy == b.Strategy &&
        (a.Revision with { Title = "" }) == (b.Revision with { Title = "" });

    static string? ValidationFallback(MergeOrderCheck check) => check.Status switch
    {
        "passed" => null,
        "unavailable" or "notChecked" => check.Detail,
        _ => throw new InvalidOperationException("Target baseline: " + check.Detail + " No ranks were assigned."),
    };

    static async Task<MergeOrderTrial> TryMergeAsync(IMergeOrderGit git, string tip, MergeOrderCandidate candidate, CancellationToken ct)
    {
        using var merge = CancellationTokenSource.CreateLinkedTokenSource(ct);
        merge.CancelAfter(TimeSpan.FromSeconds(30));
        try { return await git.MergeAsync(tip, candidate.Head, candidate.Strategy, merge.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && merge.IsCancellationRequested)
        { return new(null, "notChecked", "Local Git merge timed out."); }
    }

    static MergeOrderRow Unranked(MergeOrderCandidate candidate, MergeOrderTrial attempt, int afterStep) =>
        new(candidate.Key, attempt.Status, attempt.Detail ?? (attempt.Status switch
        {
            "conflict" => afterStep == 0 ? "Local Git conflict against the pinned target."
                : $"Local Git conflict after step {afterStep} in this simulation.",
            "alreadyIncluded" => "The candidate adds no tree changes at the cumulative prefix tried.",
            _ => "The local Git merge could not be verified.",
        }), candidate.Strategy, candidate.Assumed, attempt.Status == "conflict" ? afterStep : null);

    static async Task<(string[]? Proposal, string? Reason)> ProposeAsync(string[] ids, MergeOrderHint[] hints,
        Func<string[], MergeOrderHint[], CancellationToken, Task<string>> propose, Action<string> diagnostic, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var order = MergeOrderModel.ParseOrder(await propose(ids, hints, deadline.Token), ids);
            return (order, order is null ? "Copilot did not return each candidate exactly once." : null);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            diagnostic("Copilot order unavailable: " + ex.GetType().Name);
            return (null, ex switch
            {
                MergeOrderToolsException => ex.Message,
                TimeoutException or OperationCanceledException => "Copilot proposal timed out.",
                _ => "Copilot could not provide a proposal.",
            });
        }
    }

    internal static async Task<MergeOrderPlan> PlanAndTrialAsync(string @base, MergeOrderCandidate[] candidates,
        Dictionary<string, MergeOrderRow> rows, IMergeOrderGit git, IMergeOrderValidator validator,
        Func<string[], MergeOrderHint[], CancellationToken, Task<string>> propose, Action<int, int, int> progress,
        Action<string> diagnostic, CancellationToken ct, Action<string>? onGitOnly = null, Action<string>? onStage = null,
        TimeSpan? planningTimeout = null)
    {
        var order = new List<string>();
        var planner = "notRun";
        var trials = 0;
        var maxTrials = Math.Min(int.MaxValue, 2L * Math.Max(AppSettings.DefaultMergeOrderRunSize, candidates.Length));
        string? plannerReason = null, gitOnlyReason = null;
        var goStarted = false;
        var targetTrials = new Dictionary<string, MergeOrderTrial>(StringComparer.Ordinal);
        using var planning = CancellationTokenSource.CreateLinkedTokenSource(ct);
        planning.CancelAfter(planningTimeout ?? StageBudget(2, candidates.Length, pairwise: true));
        var planToken = planning.Token;
        var goFailed = new HashSet<string>(rows.Values.Where(row => row.Status == "checkFailed").Select(row => row.Key), StringComparer.Ordinal);
        try
        {
            var dependencies = candidates.ToDictionary(c => c.Id, _ => new HashSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);
            var paths = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            var tip = @base;
            foreach (var c in candidates)
            {
                planToken.ThrowIfCancellationRequested();
                if (await git.IsAncestorAsync(c.Head, @base, planToken))
                    rows[c.Key] = new(c.Key, "alreadyIncluded", "The pinned source is already in the target.", c.Strategy, c.Assumed);
                if (!rows.ContainsKey(c.Key)) paths[c.Id] = await git.ChangedPathsAsync(c.Common, c.Head, planToken);
            }
            var remaining = candidates.Where(c => !rows.ContainsKey(c.Key)).ToList();
            if (remaining.Count == 0) return new(planner, [], null, null, false);
            // Keep the deterministic overlap scores even when a full pair list would be too large for Copilot.
            var overlap = remaining.ToDictionary(c => c.Id, _ => 0L, StringComparer.Ordinal);
            var useModel = (long)remaining.Count * (remaining.Count - 1) / 2 <= MaxModelHints;
            var hints = new List<MergeOrderHint>();
            for (var i = 0; i < candidates.Length; i++)
            for (var j = i + 1; j < candidates.Length; j++)
            {
                planToken.ThrowIfCancellationRequested();
                var (a, b) = (candidates[i], candidates[j]);
                var aFirst = a.Head != b.Head && await git.IsAncestorAsync(a.Head, b.Head, planToken);
                var bFirst = a.Head != b.Head && !aFirst && await git.IsAncestorAsync(b.Head, a.Head, planToken);
                if (aFirst && rows.GetValueOrDefault(a.Key)?.Status != "alreadyIncluded") dependencies[b.Id].Add(a.Id);
                if (bFirst && rows.GetValueOrDefault(b.Key)?.Status != "alreadyIncluded") dependencies[a.Id].Add(b.Id);
                if (!paths.TryGetValue(a.Id, out var left) || !paths.TryGetValue(b.Id, out var right)) continue;
                var shared = left.Count <= right.Count ? left.Count(right.Contains) : right.Count(left.Contains);
                overlap[a.Id] += shared;
                overlap[b.Id] += shared;
                if (useModel) hints.Add(new(a.Id, b.Id, shared, aFirst, bFirst));
            }
            planning.CancelAfter(Timeout.InfiniteTimeSpan);
            planToken.ThrowIfCancellationRequested();
            // Only independent roots can start the order. Reuse these trials until the tip actually advances.
            onStage?.Invoke("comparing");
            foreach (var c in remaining.Where(c => dependencies[c.Id].Count == 0))
            {
                ct.ThrowIfCancellationRequested();
                var trial = await TryMergeAsync(git, @base, c, ct);
                targetTrials[c.Key] = trial;
                if (trial.Commit is null) rows[c.Key] = Unranked(c, trial, 0);
            }
            string[]? proposal = null;
            if (targetTrials.Values.Any(t => t.Commit is not null))
            {
                if (useModel)
                {
                    onStage?.Invoke("proposing");
                    (proposal, plannerReason) = await ProposeAsync(remaining.Select(c => c.Id).ToArray(), [.. hints], propose, diagnostic, ct);
                }
                else plannerReason = "Too many PR pairs for a Copilot proposal. Using local path overlap and ancestry.";
                planner = proposal is null ? "fallback" : "copilot";
            }
            remaining = proposal is null ? [.. remaining.OrderBy(c => overlap[c.Id])]
                : [.. remaining.OrderBy(c => Array.IndexOf(proposal, c.Id))];
            var included = new HashSet<string>(StringComparer.Ordinal);
            var attemptsOnTip = remaining.Where(c => rows.ContainsKey(c.Key)).Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
            // Each independent root gets one target comparison outside the cumulative trial budget.
            while (trials < maxTrials)
            {
                var c = remaining.FirstOrDefault(p => !attemptsOnTip.Contains(p.Id) && dependencies[p.Id].IsSubsetOf(included) &&
                    (gitOnlyReason is null || !goFailed.Contains(p.Key)));
                if (c is null) break;
                ct.ThrowIfCancellationRequested();
                attemptsOnTip.Add(c.Id);
                progress(order.Count(key => rows[key].Status == "passed"), order.Count, ++trials);
                var attempt = order.Count == 0 ? targetTrials[c.Key] : await TryMergeAsync(git, tip, c, ct);
                if (attempt.Commit is null)
                {
                    rows[c.Key] = Unranked(c, attempt, order.Count);
                    continue;
                }
                if (!goStarted)
                {
                    goStarted = true;
                    onStage?.Invoke("preparing");
                    var ready = await validator.PrepareAsync(ct);
                    gitOnlyReason = ValidationFallback(ready);
                    if (gitOnlyReason is null)
                    {
                        onStage?.Invoke("baseline");
                        var baseline = await validator.CheckAsync(@base, ct);
                        if (ValidationFallback(baseline) is { } reason) gitOnlyReason = "Target baseline: " + reason;
                    }
                    if (gitOnlyReason is not null) onGitOnly?.Invoke(gitOnlyReason);
                }
                if (gitOnlyReason is null)
                {
                    onStage?.Invoke("vet");
                    var check = await validator.CheckAsync(attempt.Commit, ct);
                    if (check.Status is "unavailable" or "notChecked")
                    {
                        gitOnlyReason = $"Cumulative step {order.Count + 1}: " + check.Detail;
                        onGitOnly?.Invoke(gitOnlyReason);
                    }
                    else
                    {
                        rows[c.Key] = new(c.Key, check.Status, check.Detail, c.Strategy, c.Assumed);
                        if (check.Status != "passed")
                        {
                            if (check.Status == "checkFailed") goFailed.Add(c.Key);
                            continue;
                        }
                    }
                }
                if (gitOnlyReason is not null)
                {
                    if (goFailed.Contains(c.Key)) continue;
                    rows[c.Key] = new(c.Key, "gitOnly", "Cumulative Git merge passed. Go vet not verified: " + gitOnlyReason, c.Strategy, c.Assumed);
                }
                tip = attempt.Commit;
                order.Add(c.Key);
                included.Add(c.Id);
                remaining.Remove(c);
                attemptsOnTip.Clear();
            }
            foreach (var c in remaining.Where(c => !dependencies[c.Id].IsSubsetOf(included)))
            {
                var blockedBy = candidates.Where(a => dependencies[c.Id].Contains(a.Id) && !included.Contains(a.Id))
                    .Select(a => a.Key).ToArray();
                rows[c.Key] = new(c.Key, "blocked", "Blocked by unranked ancestor PRs.", c.Strategy, c.Assumed, BlockedBy: blockedBy);
            }
        }
        catch (OperationCanceledException) when (planToken.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("Local Git planning timed out before merge trials. Try fewer PRs per analysis in Settings > Analyze merge order. No ranks were assigned.");
        }
        foreach (var c in candidates.Where(c => !rows.ContainsKey(c.Key)))
            rows[c.Key] = new(c.Key, "notChecked", "Not checked within the analysis budget.", c.Strategy, c.Assumed);
        foreach (var (key, trial) in targetTrials)
            rows[key] = rows[key] with { TargetStatus = trial.Status };
        return new(planner, [.. order], gitOnlyReason, plannerReason, goStarted);
    }

    public async ValueTask DisposeAsync()
    {
        Task? running;
        lock (_gate)
        {
            _closed = true;
            _cancel?.Cancel();
            running = _running;
        }
        try { if (running is not null) await running; }
        finally
        {
            _cancel?.Dispose();
            await _model.DisposeAsync();
        }
    }
}
