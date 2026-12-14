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
    string? GitOnlyReason = null, int Simulated = 0);
internal sealed record MergeOrderRow(string Key, string Status, string Detail, string? Strategy = null, bool Assumed = false);
internal sealed record MergeOrderResult(Guid RunId, string Status, string Detail, string Planner, string? Base,
    string[] Order, MergeOrderRow[] Rows, string? GitOnlyReason = null);

internal sealed class MergeOrderModel : IAsyncDisposable
{
    readonly ExplainModel _runtime = new(Path.Combine(SettingsStore.Dir, "MergeOrder", "runtime"));
    static readonly JsonElement Schema = JsonSerializer.SerializeToElement(new
    {
        type = "object", additionalProperties = false, required = new[] { "order" },
        properties = new { order = new { type = "array", minItems = 1, maxItems = MergeOrderService.MaxCandidates, uniqueItems = true, items = new { type = "string" } } },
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
            throw new InvalidOperationException("Copilot did not confirm an empty tool inventory.");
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
    internal const int MaxCandidates = 12;
    const int MaxTrials = 24;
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
        var (selection, candidates) = prs.SelectMergeOrder(request);
        lock (_gate)
        {
            if (_closed || _running is { IsCompleted: false })
                throw new InvalidOperationException("Wait for the current analysis and its cleanup to finish before starting another.");
            _cancel?.Dispose();
            var cancel = _cancel = new();
            _id = request.RunId;
            _running = Task.Run(() => RunAsync(request, selection, candidates, host, fallback, progress, cancel.Token));
            return _running;
        }
    }

    internal void Cancel(Guid id)
    {
        lock (_gate)
            if (id == _id && _running is { IsCompleted: false }) _cancel?.Cancel();
    }

    async Task<MergeOrderResult> RunAsync(MergeOrderRequest request, MergeOrderSelection selection, PrView[] prsForRun,
        (string Backend, string? Distro) host, string fallback, Action<MergeOrderProgress> progress, CancellationToken cancel)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        using var trialDeadline = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        trialDeadline.CancelAfter(TimeSpan.FromMinutes(8));
        var ct = deadline.Token;
        var rows = new Dictionary<string, MergeOrderRow>(StringComparer.Ordinal);
        var order = Array.Empty<string>();
        var planner = "notRun";
        string? gitOnlyReason = null;
        string? @base = null;
        var directory = Path.Combine(SettingsStore.Dir, "MergeOrder", "runs", Guid.NewGuid().ToString("N"));
        var gitDirectory = Path.Combine(directory, "git");
        var scratch = Path.Combine(directory, "model");
        var validatorDirectory = Path.Combine(directory, "validator");
        var git = new MergeOrderGit(gitDirectory);
        var validator = new MergeOrderLocal(git, validatorDirectory, host);

        void Progress(string stage, int verified = 0, int trials = 0, int simulated = 0) =>
            progress(new(request.RunId, stage, verified, selection.Members.Length, trials, @base, gitOnlyReason, simulated));
        MergeOrderResult Result(string status, string detail) => new(request.RunId, status, detail, planner, @base,
            status == "complete" ? order : [], selection.Members.Select(p => rows.GetValueOrDefault(p.Key) ??
                new(p.Key, "notChecked", "Not checked in this analysis.")).ToArray(), gitOnlyReason);

        try
        {
            Progress("pinning");
            var adapters = new Dictionary<string, (PrView Pr, PinnedPr Pin)>(StringComparer.Ordinal);
            foreach (var pr in prsForRun)
            {
                var member = selection.Members.Single(m => m.Key == pr.Key);
                PinnedPr pin;
                try { pin = await prs.ReadMergeOrderPinAsync(pr, ct); }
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
            if (adapters.Values.All(p => p.Pin.Fork)) return Result("complete", "No non-fork PRs could be pinned.");
            Progress("preparing");
            var ready = await validator.PrepareAsync(ct);
            gitOnlyReason = ValidationFallback(ready);
            var remote = await prs.ReadMergeOrderRemoteAsync(adapters.Values.First().Pr, selection.Group, ct);
            Directory.CreateDirectory(gitDirectory);
            Directory.CreateDirectory(scratch);
            await git.InitAsync(ct);
            Progress("fetching");
            if (!await git.FetchAsync(remote.Url, remote.Authorization, @base, ct))
                return Result("unavailable", "Git could not fetch the exact target commit from the checked Azure DevOps remote.");

            var baseline = ready;
            if (ready.Status == "passed")
            {
                Progress("baseline");
                baseline = await validator.CheckAsync(@base, ct);
                gitOnlyReason = ValidationFallback(baseline);
            }

            var candidates = new List<MergeOrderCandidate>();
            foreach (var (key, (_, pin)) in adapters)
            {
                if (pin.Fork) continue;
                var revision = pin.Revision;
                var assumed = pin.Strategy.Length == 0;
                var strategy = assumed ? fallback : pin.Strategy;
                if (!await git.FetchAsync(remote.Url, remote.Authorization, revision.SourceCommit, ct))
                {
                    rows[key] = new(key, "unverified", "Git could not fetch the exact pinned source commit.", strategy, assumed);
                    continue;
                }
                if (!AppSettings.ValidMergeOrderStrategy(strategy))
                    rows[key] = new(key, "unverified", "The captured Azure DevOps strategy is unsupported locally.", strategy, assumed);
                candidates.Add(new($"p{candidates.Count + 1}", key, revision.SourceCommit, revision.BaseCommit, strategy, assumed));
            }
            Progress("planning");
            var outcome = await PlanAndTrialAsync(@base, [.. candidates], rows, git, validator,
                (ids, hints, token) => _model.ProposeAsync(scratch, ids, hints, token),
                (verified, simulated, trials) => Progress("trial", verified, trials, simulated), diagnostic, trialDeadline.Token, baseline,
                reason =>
                {
                    gitOnlyReason = reason;
                    Progress("gitOnly", rows.Values.Count(row => row.Status == "passed"),
                        simulated: rows.Values.Count(row => row.Status is "passed" or "gitOnly"));
                });
            planner = outcome.Planner;
            order = outcome.Order;
            gitOnlyReason = outcome.GitOnlyReason;
            Progress("verifying", order.Count(key => rows[key].Status == "passed"), simulated: order.Length);
            try { await prs.VerifyMergeOrderDefaultBranchAsync(selection.Group, ct); }
            catch (Exception ex) when (IsPinFailure(ex))
            { return Result("stale", "The repository's default branch could not be reverified. Refresh and rerun."); }
            foreach (var (pr, pin) in adapters.Values)
            {
                PinnedPr fresh;
                try { fresh = await prs.ReadMergeOrderPinAsync(pr, ct); }
                catch (Exception ex) when (IsPinFailure(ex)) { return Result("stale", "The pinned inputs could not be reverified. Refresh and rerun."); }
                if (!SamePin(pin, fresh)) return Result("stale", "A pinned PR or target changed during analysis. Refresh and rerun.");
            }
            try
            {
                var now = prs.SelectMergeOrder(request).Selection;
                if (now.Group != selection.Group || !now.Members.SequenceEqual(selection.Members))
                    return Result("stale", "The visible group or a revision changed. Refresh and rerun.");
            }
            catch (InvalidOperationException) { return Result("stale", "The visible Needs Human group changed. Refresh and rerun."); }
            ct.ThrowIfCancellationRequested();
            return Result("complete", (gitOnlyReason is null ? "" : "Git-only fallback. Go vet not verified: " + gitOnlyReason + " ") +
                "Best effort on pinned commits; not a guarantee of Azure DevOps merge behavior or permission. " +
                "Submodule content is outside Go validation scope; submodule pin changes are left unranked.");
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

    static string? ValidationFallback(MergeOrderCheck? check) => check?.Status switch
    {
        null or "passed" => null,
        "unavailable" or "notChecked" => check.Detail,
        _ => throw new InvalidOperationException("Target baseline: " + check.Detail + " No ranks were assigned."),
    };

    internal static async Task<(string Planner, string[] Order, string? GitOnlyReason)> PlanAndTrialAsync(string @base, MergeOrderCandidate[] candidates,
        Dictionary<string, MergeOrderRow> rows, IMergeOrderGit git, IMergeOrderValidator validator,
        Func<string[], MergeOrderHint[], CancellationToken, Task<string>> propose, Action<int, int, int> progress,
        Action<string> diagnostic, CancellationToken ct, MergeOrderCheck? baseline = null, Action<string>? onGitOnly = null)
    {
        var order = new List<string>();
        var planner = "notRun";
        var trials = 0;
        var gitOnlyReason = ValidationFallback(baseline);
        if (gitOnlyReason is not null) onGitOnly?.Invoke(gitOnlyReason);
        var goFailed = new HashSet<string>(rows.Values.Where(row => row.Status == "checkFailed").Select(row => row.Key), StringComparer.Ordinal);
        try
        {
            var dependencies = candidates.ToDictionary(c => c.Id, _ => new HashSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);
            var hints = new List<MergeOrderHint>();
            var paths = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            var tip = @base;
            foreach (var c in candidates)
            {
                if (await git.IsAncestorAsync(c.Head, @base, ct))
                    rows[c.Key] = new(c.Key, "alreadyIncluded", "The pinned source is already in the target.", c.Strategy, c.Assumed);
                paths[c.Id] = await git.ChangedPathsAsync(c.Common, c.Head, ct);
            }
            for (var i = 0; i < candidates.Length; i++)
            for (var j = i + 1; j < candidates.Length; j++)
            {
                var (a, b) = (candidates[i], candidates[j]);
                var aFirst = a.Head != b.Head && await git.IsAncestorAsync(a.Head, b.Head, ct);
                var bFirst = a.Head != b.Head && !aFirst && await git.IsAncestorAsync(b.Head, a.Head, ct);
                if (aFirst && rows.GetValueOrDefault(a.Key)?.Status != "alreadyIncluded") dependencies[b.Id].Add(a.Id);
                if (bFirst && rows.GetValueOrDefault(b.Key)?.Status != "alreadyIncluded") dependencies[a.Id].Add(b.Id);
                var shared = paths[a.Id].Count <= paths[b.Id].Count
                    ? paths[a.Id].Count(paths[b.Id].Contains) : paths[b.Id].Count(paths[a.Id].Contains);
                hints.Add(new(a.Id, b.Id, shared, aFirst, bFirst));
            }
            var remaining = candidates.Where(c => !rows.ContainsKey(c.Key)).ToList();
            if (remaining.Count == 0) return (planner, [], gitOnlyReason);
            var ids = remaining.Select(c => c.Id).ToArray();
            var idSet = ids.ToHashSet(StringComparer.Ordinal);
            var usableHints = hints.Where(h => idSet.Contains(h.First) && idSet.Contains(h.Second)).ToArray();
            string[]? proposal = null;
            using (var modelDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                modelDeadline.CancelAfter(TimeSpan.FromSeconds(30));
                try { proposal = MergeOrderModel.ParseOrder(await propose(ids, usableHints, modelDeadline.Token), ids); }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    diagnostic("Copilot order unavailable: " + ex.GetType().Name);
                }
            }
            planner = proposal is null ? "fallback" : "copilot";
            var preference = proposal ?? [.. remaining.OrderBy(c => usableHints.Where(h => h.First == c.Id || h.Second == c.Id)
                .Sum(h => h.SharedPaths)).Select(c => c.Id)];
            remaining = [.. remaining.OrderBy(c => Array.IndexOf(preference, c.Id))];
            var included = new HashSet<string>(StringComparer.Ordinal);
            var attemptsOnTip = new HashSet<string>(StringComparer.Ordinal);
            while (trials < MaxTrials)
            {
                var c = remaining.FirstOrDefault(p => !attemptsOnTip.Contains(p.Id) && dependencies[p.Id].IsSubsetOf(included) &&
                    (gitOnlyReason is null || !goFailed.Contains(p.Key)));
                if (c is null) break;
                ct.ThrowIfCancellationRequested();
                attemptsOnTip.Add(c.Id);
                progress(order.Count(key => rows[key].Status == "passed"), order.Count, ++trials);
                var attempt = await git.MergeAsync(tip, c.Head, c.Strategy, ct);
                if (attempt.Commit is null)
                {
                    rows[c.Key] = new(c.Key, attempt.Status, attempt.Detail ?? (attempt.Status switch
                    {
                        "conflict" => "Git found a conflict at the cumulative prefix tried.",
                        "alreadyIncluded" => "The candidate adds no tree changes at the cumulative prefix tried.",
                        _ => "The local Git merge could not be verified.",
                    }), c.Strategy, c.Assumed);
                    continue;
                }
                if (gitOnlyReason is null)
                {
                    var check = await validator.CheckAsync(attempt.Commit, ct);
                    if (check.Status is "unavailable" or "notChecked")
                    {
                        gitOnlyReason = check.Detail;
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
                rows[c.Key] = new(c.Key, "unverified", "A pinned ancestor PR was not verified in the prefix.", c.Strategy, c.Assumed);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Only the independently reverified prefix can be returned after the soft trial deadline.
        }
        foreach (var c in candidates.Where(c => !rows.ContainsKey(c.Key)))
            rows[c.Key] = new(c.Key, "notChecked", "Not checked within the analysis budget.", c.Strategy, c.Assumed);
        return (planner, [.. order], gitOnlyReason);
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
