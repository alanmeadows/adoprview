using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace AdoPrView;

public sealed partial class PrService
{
    const int MergeChecksPerRefresh = 4;
    const int MergeFastAttempts = 2;
    readonly record struct MergePins(string Source, string Target);
    readonly record struct MergeObservation(string Status, MergePins? Pins, string? EvaluationId);
    readonly record struct MergeHeadRead(string Commit, long Sequence);

    sealed class MergeCheck
    {
        public DateTimeOffset? RequestedAt;
        public DateTimeOffset NextAttempt;
        public MergePins? AttemptedPins;
        public int Attempts;
        public int Failures;
        public DateTimeOffset? LastAttemptAt;
        public long ForceHandled;
        public MergeObservation? AttemptedObservation;
        public MergeObservation? BeforeRequest;
        public string? Error;
        public MergeObservation? ErrorObservation;
    }

    readonly Dictionary<string, MergeCheck> _mergeChecks = new(StringComparer.OrdinalIgnoreCase);
    long _mergeForce;
    long _mergeHeadRead;

    static bool MergeRestartDeferred(string status) => status is "queued" or "notSet";
    static bool TerminalMerge(string status) => status is "succeeded" or "conflicts" or "failure" or "rejectedByPolicy";
    TimeSpan MergeCadence => TimeSpan.FromMinutes(Math.Max(1, _store.Current.MergeCheckMinutes));
    TimeSpan MergeRetryDelay(MergeCheck check) =>
        check.Attempts >= MergeFastAttempts || check.Failures >= MergeFastAttempts ? MergeCadence * 3 : MergeCadence;
    bool Monitored(PrView pr) => pr.IsActive && !pr.IsHidden && !pr.IsIgnoredDraft && !(_store.Current.IgnoreDrafts && pr.IsDraft) &&
        !_store.Current.Hidden.Contains(pr.Key, StringComparer.OrdinalIgnoreCase) &&
        _store.Current.Repos.Any(r => r.Key == $"{pr.Org}/{pr.Project}/{pr.Repo}".ToLowerInvariant());

    static string? MergeCommit(string? sha) =>
        sha is { Length: 40 or 64 } && sha.All(Uri.IsHexDigit) && sha.Any(c => c != '0') ? sha.ToLowerInvariant() : null;

    static MergePins? Pins(string? source, string? target) =>
        MergeCommit(source) is { } s && MergeCommit(target) is { } t ? new(s, t) : null;
    static MergePins? CurrentPins(PrView pr) => Pins(pr.CurrentSourceCommit, pr.CurrentTargetCommit);
    static MergeObservation ObserveMerge(PrView pr) =>
        new(pr.MergeStatus, Pins(pr.LastMergeSourceCommit, pr.LastMergeTargetCommit), pr.MergeEvaluationId);

    internal static MergeFreshness PreviewFreshness(PrView pr) =>
        CurrentPins(pr) is not { } current || ObserveMerge(pr).Pins is not { } preview ? MergeFreshness.Unverified
        : current == preview ? MergeFreshness.Current : MergeFreshness.Earlier;

    static Gate MergeGate(PrView pr)
    {
        var freshness = PreviewFreshness(pr);
        var automatic = (pr.IsMine || pr.IsWatched) && pr.MergeRecheckRetryEligible;
        var retry = automatic
            ? pr.MergeRecheckRetryAt == default ? "A merge re-check is scheduled."
                : $"Next automatic attempt on a refresh at or after {pr.MergeRecheckRetryAt:u}."
            : "Use Re-check merge to request a new preview.";
        Gate unverified = pr.MergeCheckError is not null || pr.MergeRecheckError is not null
            ? new("warn", "Check error")
            : pr.MergeRecheckAwaitingEvidence
                ? new("na", "Waiting for ADO", $"ADO accepted the request; waiting for an updated merge result. {retry}")
                : new("warn", automatic ? "Retry scheduled" : "Unverified",
                    $"The current source and target revisions have not been verified by ADO. {retry}");
        if (pr.LocalMerge is { } local && CurrentPins(pr) is { } pins)
        {
            var description = local.State switch
            {
                "fail" => "Local Git found merge conflicts.",
                "na" => "Local Git found no conflicts. This is not ADO approval or a policy check.",
                "pending" => "Checking for conflicts with local Git.",
                _ => $"{local.Detail} The local check will retry on a later refresh. {retry}",
            };
            unverified = local with { Detail = $"{description} {pr.SourceBranch} ({pins.Source[..12]}) into {pr.TargetBranch} ({pins.Target[..12]}). ADO reported '{pr.MergeStatus}' without a matching preview for these commits." };
        }
        Gate gate = pr.MergeStatus switch
        {
            "failure" => new("fail", "Failed", pr.MergeFailure),
            "rejectedByPolicy" => new("fail", "Rejected", pr.MergeFailure),
            "queued" => new("pending", "Queued", "ADO reports a queued merge evaluation; human actions can proceed."),
            "succeeded" when freshness == MergeFreshness.Current => new("ok", "Clean"),
            "conflicts" when freshness == MergeFreshness.Current => new("fail", "Conflicts", $"Conflicts with {pr.TargetBranch}"),
            "succeeded" or "conflicts" => unverified,
            _ => new("warn", "Unknown", "ADO has not reported a completed merge preview."),
        };
        var details = new[] { gate.Detail, pr.MergeCheckError, pr.MergeRecheckError };
        return gate with { Detail = string.Join(" ", details.Where(s => !string.IsNullOrEmpty(s))) };
    }

    Task<MergeHeadRead> CachedMergeHead(string api, string repoId, string branchRef,
        ConcurrentDictionary<string, Lazy<Task<MergeHeadRead>>> heads) =>
        heads.GetOrAdd($"{api}{repoId}/{branchRef}", _ => new(async () =>
            new(await GetHeadAsync(api, repoId, branchRef), Interlocked.Increment(ref _mergeHeadRead)))).Value;

    static (string Api, string RepoId)? SourceRepository(PrView pr, JsonNode json)
    {
        if (json["forkSource"] is null) return (Api(pr.Org, pr.Project), pr.RepoId);
        var fork = json["forkSource"]?["repository"];
        var forkId = S(fork?["id"]);
        var forkProject = S(fork?["project"]?["id"]);
        if (string.IsNullOrWhiteSpace(forkId) || string.IsNullOrWhiteSpace(forkProject)) return null;
        return (Api(pr.Org, forkProject), forkId);
    }

    async Task ReadMergeHeadsAsync(PrView pr, JsonNode json, ConcurrentDictionary<string, Lazy<Task<MergeHeadRead>>> heads)
    {
        var targetRef = S(json["targetRefName"]);
        var sourceRef = S(json["sourceRefName"]);
        pr.CurrentSourceCommit = pr.CurrentTargetCommit = pr.MergeCheckError = null;
        pr.CurrentSourceRead = pr.CurrentTargetRead = null;
        if (targetRef != pr.TargetRef || Branch(sourceRef) != pr.SourceBranch || (json["forkSource"] is not null) != pr.IsFork)
        {
            pr.MergeCheckError = "PR branches changed; refresh the PR before re-checking its merge preview.";
            return;
        }

        var api = Api(pr.Org, pr.Project);
        var target = ReadHead("target", api, pr.RepoId, targetRef);
        var source = SourceRepository(pr, json) is { } repo
            ? ReadHead("source", repo.Api, repo.RepoId, sourceRef)
            : Task.FromResult<(MergeHeadRead? Head, string? Error)>((null, "Cannot verify merge source: ADO did not identify the fork repository and project."));
        var (targetHead, targetError) = await target;
        var (sourceHead, sourceError) = await source;
        pr.CurrentTargetCommit = targetHead?.Commit;
        pr.CurrentTargetRead = targetHead?.Sequence;
        pr.CurrentSourceCommit = sourceHead?.Commit;
        pr.CurrentSourceRead = sourceHead?.Sequence;
        pr.MergeCheckError = sourceError is null ? targetError : targetError is null ? sourceError : $"{targetError} {sourceError}";

        async Task<(MergeHeadRead? Head, string? Error)> ReadHead(string side, string branchApi, string repoId, string branchRef)
        {
            try { return (await CachedMergeHead(branchApi, repoId, branchRef, heads), null); }
            catch (Exception ex) { return (null, $"Cannot verify merge {side}: {ex.Message}"); }
        }
    }

    MergeCheck CheckFor(PrView pr)
    {
        if (!_mergeChecks.TryGetValue(pr.Key, out var check)) _mergeChecks[pr.Key] = check = new();
        return check;
    }

    void ApplyMergeCheckState(PrView pr, bool freshObservation = true)
    {
        var check = CheckFor(pr);
        if (freshObservation && check.ErrorObservation is { } failed &&
            TerminalMerge(pr.MergeStatus) && PreviewFreshness(pr) == MergeFreshness.Current &&
            ObserveMerge(pr) != failed)
        {
            check.Error = null;
            check.ErrorObservation = null;
            check.Failures = 0;
        }
        if (freshObservation && check.BeforeRequest is { } before)
        {
            var observed = ObserveMerge(pr);
            // A successful HTTP write is not evidence that ADO ran a new evaluation.
            if (observed.Status == "queued" || TerminalMerge(observed.Status) &&
                (observed.Status != before.Status || observed.Pins is not null && observed.Pins != before.Pins ||
                 observed.EvaluationId is not null && observed.EvaluationId != before.EvaluationId))
                check.BeforeRequest = null;
        }
        pr.MergeRecheckRequestedAt = check.RequestedAt;
        pr.MergeRecheckAwaitingEvidence = check.BeforeRequest is not null;
        pr.MergeRecheckPending = pr.MergeStatus == "queued";
        pr.MergeRecheckFailure = check.Error;
        pr.MergeRecheckRetryAt = check.NextAttempt;
        pr.LocalMerge = LocalGate(pr);
        pr.MergeRecheckRetryEligible = Monitored(pr) && CanAutomaticallyRecheck(pr) && NeedsAutomaticCheck(pr, check);
        SetMergeRecheckError(pr);
    }

    static void SetMergeRecheckError(PrView pr) =>
        pr.MergeRecheckError = pr.MergeRecheckFailure is null ? null : pr.MergeRecheckFailure + (
            !pr.IsMine && !pr.IsWatched ? " Use Re-check merge to retry."
            : !pr.MergeRecheckRetryEligible ? " Automatic re-checks are paused without a verified eligible preview."
            : $" Retrying on a later refresh (not before {pr.MergeRecheckRetryAt:u}).");

    static bool CanAutomaticallyRecheck(PrView pr) => CurrentPins(pr) is not null && TerminalMerge(pr.MergeStatus) &&
        (pr.MergeStatus != "conflicts" || PreviewFreshness(pr) != MergeFreshness.Current);

    bool NeedsAutomaticCheck(PrView pr, MergeCheck check)
    {
        if (check.ForceHandled < _mergeForce) return true;
        if (pr.LocalMerge is { State: not "warn" }) return false;
        return (check.Error is not null && check.Attempts < MergeFastAttempts && check.Failures < MergeFastAttempts &&
                check.AttemptedPins == CurrentPins(pr) && check.AttemptedObservation == ObserveMerge(pr)) ||
            (pr.MergeStatus is "succeeded" or "conflicts" && PreviewFreshness(pr) != MergeFreshness.Current);
    }

    bool AutomaticCheckDue(PrView pr, MergeCheck check)
    {
        if (!Monitored(pr) || (!pr.IsMine && !pr.IsWatched) || !CanAutomaticallyRecheck(pr)) return false;
        var samePins = check.AttemptedPins == CurrentPins(pr);
        if ((samePins || check.BeforeRequest is not null || check.Error is not null) &&
            _time.GetUtcNow() < check.NextAttempt) return false;
        return NeedsAutomaticCheck(pr, check);
    }

    List<PrView> PlanMergeChecks(List<PrView> prs, bool force)
    {
        if (force) _mergeForce++;
        if (_localResults.Count > 256)
        {
            var active = prs.Select(LocalCandidate).OfType<LocalPair>().ToHashSet();
            foreach (var key in _localResults.Keys.Where(k => !active.Contains(k))) _localResults.Remove(key);
        }
        foreach (var pr in prs.Where(p => p.Error is null && Monitored(p)))
        {
            ApplyMergeCheckState(pr);
            if (pr.MergeStatus == "conflicts" && PreviewFreshness(pr) == MergeFreshness.Current)
                CheckFor(pr).ForceHandled = _mergeForce;
            Classify(pr);
        }
        return prs.Where(p => p.Error is null && AutomaticCheckDue(p, CheckFor(p)))
            .OrderBy(p => CheckFor(p).LastAttemptAt)
            .ThenByDescending(p => p.MergeStatus == "conflicts")
            .Take(MergeChecksPerRefresh).ToList();
    }

    string MergeCheckSummary(IEnumerable<PrView> prs, int scheduled = 0)
    {
        var visible = prs.Where(p => p.Error is null && Monitored(p)).ToList();
        var accepted = visible.Count(p => p.MergeRecheckRequestedAt is not null);
        return $"Merge re-check: {accepted} {(accepted == 1 ? "PR" : "PRs")} with accepted requests" +
            $"{(scheduled > 0 ? $", {scheduled} scheduled" : "")}, " +
            $"{visible.Count(p => p.MergeRecheckAwaitingEvidence)} awaiting ADO evidence, " +
            $"{visible.Count(p => p.MergeRecheckPending)} queued by ADO, " +
            $"{visible.Count(p => p.MergeRecheckError is not null || p.MergeCheckError is not null)} with re-check/ref errors";
    }

    async Task RunMergeChecksAsync(List<PrView> planned)
    {
        for (var i = 0; i < planned.Count; i++)
        {
            var pr = planned[i].CopyForMergeCheck();
            var remaining = planned.Count - i - 1;
            try
            {
                await RequestMergeCheckAsync(pr, automatic: true, accepted: () =>
                    PublishMergeCheck(pr.CopyForMergeCheck(), remaining, freshObservation: false));
            }
            catch (Exception ex) { RecordMergeFailure(pr, ex); }
            PublishMergeCheck(pr, remaining);
        }
    }

    void PublishMergeCheck(PrView pr, int scheduled = 0, bool freshObservation = true)
    {
        ApplyMergeCheckState(pr, freshObservation);
        Classify(pr);
        ReplaceOne(pr, scheduled);
    }

    void RecordMergeFailure(PrView pr, Exception ex)
    {
        ApplyMergeCheckState(pr);
        var check = CheckFor(pr);
        check.Failures = Math.Min(MergeFastAttempts, check.Failures + 1);
        if (check.Failures >= MergeFastAttempts) check.ForceHandled = _mergeForce;
        var retryAt = _time.GetUtcNow() + (check.Attempts >= MergeFastAttempts || check.Failures >= MergeFastAttempts
            ? MergeRetryDelay(check) : TimeSpan.FromSeconds(Math.Max(30, _store.Current.RefreshSeconds)));
        if (check.BeforeRequest is null || retryAt > check.NextAttempt) check.NextAttempt = retryAt;
        check.Error = $"Merge re-check failed: {ex.Message}.";
        check.ErrorObservation = ObserveMerge(pr);
    }

    static void ReadMergeFields(PrView pr, JsonNode json)
    {
        pr.MergeStatus = S(json["mergeStatus"]);
        pr.LastMergeSourceCommit = S(json["lastMergeSourceCommit"]?["commitId"]);
        pr.LastMergeTargetCommit = S(json["lastMergeTargetCommit"]?["commitId"]);
        pr.MergeEvaluationId = S(json["mergeId"]) is { Length: > 0 } id && id != Guid.Empty.ToString() ? id : null;
        pr.MergeFailure = json["mergeFailureMessage"] is null ? null : S(json["mergeFailureMessage"]);
    }

    async Task ReadMergeDetailAsync(PrView pr, JsonNode json)
    {
        if (I(json["pullRequestId"]) != pr.Id ||
            !S(json["repository"]?["id"]).Equals(pr.RepoId, StringComparison.OrdinalIgnoreCase) ||
            !S(json["repository"]?["project"]?["id"]).Equals(pr.ProjectId, StringComparison.OrdinalIgnoreCase))
            throw new AdoException("ADO returned a different PR identity; the result was not applied.");
        if (S(json["status"]) is not { Length: > 0 } status || S(json["mergeStatus"]).Length == 0)
            throw new AdoException("ADO did not return the PR's active and merge status.");
        if (_store.Current.IgnoreDrafts && json["isDraft"] is null)
            throw new AdoException("ADO did not confirm whether the PR is a draft.");
        if (json["isDraft"] is not null) pr.IsDraft = B(json["isDraft"]);
        pr.IsIgnoredDraft = _store.Current.IgnoreDrafts && pr.IsDraft;
        pr.IsActive = status == "active";
        pr.CompletedAt = CompletedAt(json);
        ReadMergeFields(pr, json);
        if (Monitored(pr)) await ReadMergeHeadsAsync(pr, json, new());
    }

    async Task<MergeRecheckResult> RequestMergeCheckAsync(PrView pr, bool automatic = false, Action? accepted = null)
    {
        var skipped = new MergeRecheckResult(false, $"!{pr.Id} is no longer active, monitored or eligible; no merge re-check requested.");
        if (!Monitored(pr)) return skipped;
        var check = CheckFor(pr);
        check.LastAttemptAt = _time.GetUtcNow();
        var cur = await _ado.GetAsync(PrApi(pr));
        await ReadMergeDetailAsync(pr, cur);
        ApplyMergeCheckState(pr);
        MarkWatched([pr]);
        if (!Monitored(pr)) return skipped;
        if (MergeRestartDeferred(pr.MergeStatus))
            return new(false, $"!{pr.Id} reports merge status {pr.MergeStatus}; it was not restarted.");
        if (check.BeforeRequest is not null && _time.GetUtcNow() < check.NextAttempt)
            return new(false, $"ADO already accepted a re-check for !{pr.Id}; no new evaluation has been observed yet.");
        if (automatic && !AutomaticCheckDue(pr, check))
        {
            if (pr.MergeStatus == "conflicts" && PreviewFreshness(pr) == MergeFreshness.Current) check.ForceHandled = _mergeForce;
            return skipped;
        }

        // Keep the existing REST trigger; only a subsequent GET is evaluation evidence.
        var mergeOptions = cur["mergeOptions"]?.DeepClone() ?? new JsonObject();
        try
        {
            await _ado.PatchOnceAsync(PrApi(pr), new JsonObject { ["mergeOptions"] = mergeOptions }, () =>
            {
                MarkWatched([pr]);
                if (!Monitored(pr) || automatic && (!pr.IsMine && !pr.IsWatched)) return false;
                var pins = CurrentPins(pr);
                if (pins is not null && check.AttemptedPins != pins)
                {
                    check.AttemptedPins = pins;
                    check.Attempts = check.Failures = 0;
                }
                check.Attempts = Math.Min(MergeFastAttempts, check.Attempts + 1);
                check.AttemptedObservation = ObserveMerge(pr);
                if (automatic) check.ForceHandled = _mergeForce;
                return true;
            });
        }
        catch (AdoRequestSkippedException) { return skipped; }

        // An accepted manual request also satisfies any outstanding forced sweep.
        if (!automatic) check.ForceHandled = _mergeForce;
        check.RequestedAt = _time.GetUtcNow();
        check.NextAttempt = check.RequestedAt.Value + MergeRetryDelay(check);
        check.Error = null;
        check.ErrorObservation = null;
        check.Failures = 0;
        check.BeforeRequest = ObserveMerge(pr);
        accepted?.Invoke();

        try { await ReadMergeDetailAsync(pr, await _ado.GetAsync(PrApi(pr))); }
        catch (Exception ex)
        {
            pr.MergeCheckError = $"ADO accepted the merge re-check, but PR read-back failed: {ex.Message}.";
            pr.CurrentSourceCommit = pr.CurrentTargetCommit = null;
            pr.CurrentSourceRead = pr.CurrentTargetRead = null;
            return new(true, pr.MergeCheckError);
        }
        ApplyMergeCheckState(pr);
        return new(true, pr.MergeRecheckPending ? $"ADO accepted the merge re-check for !{pr.Id} and reports it queued."
            : pr.MergeRecheckAwaitingEvidence ? $"ADO accepted the merge re-check for !{pr.Id}; no new evaluation observed yet."
            : pr.LocalMerge is not null ? $"ADO accepted the merge re-check for !{pr.Id}; its preview still does not match both heads."
            : $"ADO accepted the merge re-check for !{pr.Id}. Latest observed preview: {MergeGate(pr).Label}.");
    }

    public async Task<MergeRecheckResult> RestartMergeAsync(string key)
    {
        await _refreshGate.WaitAsync();
        try
        {
            var existing = Find(key);
            if (!Monitored(existing)) return new(false, $"!{existing.Id} is hidden or no longer monitored; no merge re-check requested.");
            var repo = _store.Current.Repos.First(r => r.Key == $"{existing.Org}/{existing.Project}/{existing.Repo}".ToLowerInvariant());
            var pr = await BuildAsync(repo, existing.Id, (await GetMeAsync(repo.Org)).Id, new(), PopTarget.FromPr(existing));
            MergeRecheckResult result;
            try { result = await RequestMergeCheckAsync(pr, accepted: () => PublishMergeCheck(pr.CopyForMergeCheck(), freshObservation: false)); }
            catch (Exception ex)
            {
                RecordMergeFailure(pr, ex);
                PublishMergeCheck(pr);
                throw new InvalidOperationException(pr.MergeRecheckError, ex);
            }
            PublishMergeCheck(pr);
            return result;
        }
        finally { _refreshGate.Release(); }
    }
}
