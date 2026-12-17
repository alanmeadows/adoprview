using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace AdoPrView;

public sealed partial class PrService : IAsyncDisposable
{
    const int LocalBatchSize = 16;
    readonly record struct LocalRepo(string Org, Guid Project, Guid Repo);
    readonly record struct LocalPair(LocalRepo Repo, MergePins Pins);
    static readonly Gate CheckingGit = new("pending", "Checking Git");
    readonly Dictionary<LocalPair, (Gate Result, DateTimeOffset RetryAt)> _localResults = new();
    readonly Dictionary<LocalRepo, MergeOrderGit> _localRepos = new();
    readonly CancellationTokenSource _localStop = new();
    string? _localRoot;
    Task? _localWorker;
    internal Task LocalChecks { get { lock (_snapGate) return _localWorker ?? Task.CompletedTask; } }
    internal Func<ProcessStartInfo, CancellationToken, Task<MergeOrderCommand>> LocalFetch { get; init; } =
        (info, ct) => MergeOrderProcess.RunAsync(info, ct);

    static LocalRepo? LocalRepository(PrView pr) =>
        Identity(pr) is { } id ? new(id.Org, id.Project, id.Repo) : null;

    LocalPair? LocalCandidate(PrView pr)
    {
        if (_localStop.IsCancellationRequested || pr.Error is not null || pr.IsFork || pr.MergeCheckError is not null ||
            pr.MergeStatus is not ("succeeded" or "conflicts") || PreviewFreshness(pr) == MergeFreshness.Current ||
            CurrentPins(pr) is not { Source.Length: 40, Target.Length: 40 } pins || LocalRepository(pr) is not { } id ||
            !Monitored(pr) || !pr.IsMine && !WatchedAuthor(pr.IsMine, pr.Author, _store.Current.Whitelist)) return null;
        var configured = _store.Current.Repos.FirstOrDefault(r => r.Key == RepoRef.KeyFor(pr.Org, pr.Project, pr.Repo));
        if (configured is null ||
            configured.RepoId is not null && (!Guid.TryParse(configured.RepoId, out var repo) || repo != id.Repo) ||
            configured.ProjectId is not null && (!Guid.TryParse(configured.ProjectId, out var project) || project != id.Project)) return null;
        return new(id, pins);
    }

    Gate? LocalGate(PrView pr)
    {
        if (LocalCandidate(pr) is not { } pair) return null;
        if (!_localResults.TryGetValue(pair, out var entry) ||
            entry.Result.State == "warn" && _time.GetUtcNow() >= entry.RetryAt) return CheckingGit;
        return entry.Result;
    }

    // In a stack, a child's target is its parent's source. Only the fork's target belongs to this repo.
    PrView RefreshLocalHeads(PrView pr, PrView updated)
    {
        if (pr.LocalMerge is null || pr.IsFork || LocalRepository(pr) is not { } repo || LocalRepository(updated) != repo)
            return pr;

        MergeHeadRead? NewerHead(string branch, long? previous, string? commit)
        {
            if (branch == updated.TargetBranch && updated.CurrentTargetRead is long targetRead && targetRead > previous &&
                updated.CurrentTargetCommit is { } target && target != commit) return new(target, targetRead);
            if (!updated.IsFork && branch == updated.SourceBranch && updated.CurrentSourceRead is long sourceRead &&
                sourceRead > previous && updated.CurrentSourceCommit is { } source && source != commit) return new(source, sourceRead);
            return null;
        }

        var source = NewerHead(pr.SourceBranch, pr.CurrentSourceRead, pr.CurrentSourceCommit);
        var target = NewerHead(pr.TargetBranch, pr.CurrentTargetRead, pr.CurrentTargetCommit);
        if (source is null && target is null) return pr;
        var copy = pr.CopyForMergeCheck();
        if (source is { } s) (copy.CurrentSourceCommit, copy.CurrentSourceRead) = (s.Commit, s.Sequence);
        if (target is { } t) (copy.CurrentTargetCommit, copy.CurrentTargetRead) = (t.Commit, t.Sequence);
        if (copy.ReviewVote is { Target: not null } vote)
            copy.ReviewVote = vote with { CanApprove = false, Target = null, Detail = "A branch changed. Refresh this PR before approving." };
        ApplyMergeCheckState(copy, freshObservation: false);
        Classify(copy);
        return copy;
    }

    // One worker takes the next batch from the latest snapshot, never a backlog of obsolete polls.
    void StartLocalChecks(Snapshot snapshot)
    {
        if (_localWorker is null && !_localStop.IsCancellationRequested && snapshot.Error is null &&
            !snapshot.Refreshing && snapshot.Prs.Any(p => p.LocalMerge == CheckingGit))
            _localWorker = Task.Run(() => RunLocalChecksAsync(_localStop.Token));
    }

    async Task RunLocalChecksAsync(CancellationToken stop)
    {
        try
        {
            while (true)
            {
                PrView row;
                LocalPair[] batch;
                lock (_snapGate)
                {
                    var jobs = _snapshot.Prs.Where(p => p.LocalMerge == CheckingGit)
                        .Select(p => (Row: p, Pair: LocalCandidate(p))).Where(j => j.Pair.HasValue).ToList();
                    var first = jobs.FirstOrDefault();
                    if (_snapshot.Error is not null || first.Pair is not { } head) { _localWorker = null; return; }
                    row = first.Row;
                    batch = jobs.Select(j => j.Pair!.Value).Where(j => j.Repo == head.Repo).Distinct().Take(LocalBatchSize).ToArray();
                }
                stop.ThrowIfCancellationRequested();
                var results = await CheckLocalBatchAsync(row, batch, stop);

                // Serialize only publication with ADO reads/actions, not the fetch or merge-tree.
                await _refreshGate.WaitAsync(stop);
                try
                {
                    lock (_snapGate)
                    {
                        stop.ThrowIfCancellationRequested();
                        var current = _snapshot;
                        if (current.Error is not null) continue;
                        var changed = false;
                        var list = current.Prs.Select(pr =>
                        {
                            if (pr.LocalMerge != CheckingGit || LocalCandidate(pr) is not { } pair ||
                                !results.TryGetValue(pair, out var result)) return pr;
                            _localResults[pair] = (result, _time.GetUtcNow() + MergeCadence);
                            var copy = pr.CopyForMergeCheck();
                            ApplyMergeCheckState(copy, freshObservation: false);
                            Classify(copy);
                            changed = true;
                            return copy;
                        }).ToList();
                        if (changed) PublishRows(current, Sort(list), current.Completed);
                    }
                }
                finally { _refreshGate.Release(); }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    async Task<Dictionary<LocalPair, Gate>> CheckLocalBatchAsync(PrView pr, LocalPair[] batch, CancellationToken stop)
    {
        var results = new Dictionary<LocalPair, Gate>();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(TimeSpan.FromMinutes(3));
        var ct = limit.Token;
        try
        {
            var repo = batch[0].Repo;
            if (!_localRepos.TryGetValue(repo, out var git))
            {
                _localRoot ??= Directory.CreateTempSubdirectory("adoprview-merge-").FullName;
                git = new(Directory.CreateDirectory(Path.Combine(_localRoot, _localRepos.Count.ToString())).FullName);
                await git.InitAsync(ct);
                _localRepos.Add(repo, git);
            }
            var remote = await ReadGitRemoteAsync(pr, Identity(pr)!, requireDefault: false, ct);
            // Settings or heads can change while waiting for ADO throttling and authorization.
            var current = Current;
            if (current.Error is not null) return results;
            var pending = current.Prs.Where(p => p.LocalMerge == CheckingGit).Select(LocalCandidate).OfType<LocalPair>().ToHashSet();
            batch = batch.Where(pending.Contains).ToArray();
            if (batch.Length == 0) return results;
            var pins = batch.SelectMany(j => new[] { j.Pins.Target, j.Pins.Source }).Distinct().ToArray();
            await git.FetchPinsAsync(remote.Url, remote.Authorization, pins, LocalFetch, ct);
            foreach (var pair in batch)
            {
                try
                {
                    results[pair] = await git.HasConflictsAsync(pair.Pins.Target, pair.Pins.Source, ct)
                        ? new("fail", "Local conflict") : new("na", "Local clean");
                }
                catch (IOException ex) { results[pair] = new("warn", "Git error", ex.Message); }
            }
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or
            InvalidDataException or UnauthorizedAccessException or InvalidOperationException or AdoException or
            HttpRequestException or JsonException or OperationCanceledException)
        {
            stop.ThrowIfCancellationRequested();
            var reason = ex switch
            {
                Win32Exception => "Could not start Git for Windows. Install Git 2.38 or later on PATH.",
                OperationCanceledException => "The local Git check timed out.",
                AdoException or HttpRequestException or JsonException => "Could not read the ADO repository or obtain Git access.",
                _ => ex.Message,
            };
            foreach (var pair in batch) results.TryAdd(pair, new("warn", "Git error", reason));
        }
        return results;
    }

    public async ValueTask DisposeAsync()
    {
        await _localStop.CancelAsync();
        await LocalChecks;
        if (_localRoot is not null) await Task.Run(() => MergeOrderGit.DeleteOwnedDirectoryAsync(_localRoot));
    }
}
