using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AdoPrView;

internal sealed record MergeOrderRequest(Guid RunId, string Lane, string Scope, string Query, string Repo, string[] Keys);

internal sealed record MergeOrderGroup(string Org, Guid Project, Guid Repo, string Target);
internal sealed record MergeOrderMember(string Key, int Id, bool Fork, string Source, string Target, string? Head, string? Base, int? Iteration, string? Strategy);
internal sealed record MergeOrderSelection(MergeOrderGroup Group, string RepoKey, MergeOrderMember[] Members);

public sealed partial class PrService
{
    internal (MergeOrderSelection Selection, PrView[] Prs) SelectMergeOrder(MergeOrderRequest request) =>
        SelectMergeOrder(Current, _store.Current, request);

    internal static (MergeOrderSelection Selection, PrView[] Prs) SelectMergeOrder(Snapshot snapshot,
        AppSettings settings, MergeOrderRequest request)
    {
        if (request.RunId == Guid.Empty || request.Lane != "needsHuman" || request.Scope is not ("all" or "mine" or "watched") ||
            request.Query is null or { Length: > 512 } || request.Repo is null or { Length: > 256 } ||
            request.Keys is not { Length: > 0 } || request.Keys.Length > settings.MergeOrderRunSize ||
            request.Keys.Any(k => string.IsNullOrEmpty(k) || k.Length > 80))
            throw new InvalidOperationException("Invalid Needs Human selection. Check Settings > Analyze merge order and retry.");
        if (snapshot.Error is not null) throw new InvalidOperationException("Refresh Needs Human before analyzing merge order.");
        var visible = MergeOrderView(snapshot, settings, request)
            .Select(p => (Pr: p, Group: Group(p, snapshot.DefaultBranches)))
            .Where(p => p.Group is not null).ToArray();
        var first = visible.SingleOrDefault(p => p.Pr.Key == request.Keys[0]);
        if (first.Group is not { } group)
            throw new InvalidOperationException("The selected PR is no longer eligible or its repository's default branch could not be verified. Refresh and retry.");
        if (visible.Any(p => p.Group != group))
            throw new InvalidOperationException("Select one repository in the dashboard repository filter.");
        // The dashboard owns stable row order and prior ranks. Trust only the order, not eligibility or run size.
        var eligible = visible.ToDictionary(p => p.Pr.Key, p => p.Pr, StringComparer.Ordinal);
        if (request.Keys.Length != Math.Min(settings.MergeOrderRunSize, eligible.Count) ||
            request.Keys.Distinct(StringComparer.Ordinal).Count() != request.Keys.Length || !request.Keys.All(eligible.ContainsKey))
            throw new InvalidOperationException("The visible Needs Human group changed. Refresh and retry.");
        var prs = request.Keys.Select(key => eligible[key]).ToArray();
        return (new(group, RepoRef.KeyFor(first.Pr.Org, first.Pr.Project, first.Pr.Repo), prs.Select(MergeOrderMemberFor).ToArray()), prs);
    }

    static IEnumerable<PrView> MergeOrderView(Snapshot snapshot, AppSettings settings, MergeOrderRequest request)
    {
        var hidden = settings.Hidden.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var terms = request.Query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return snapshot.Prs.Where(p =>
            p.IsActive && !p.IsDraft && !p.IsIgnoredDraft && p.Lane == Lane.NeedsHuman && p.Error is null &&
            !p.IsHidden && !hidden.Contains(p.Key) &&
            (request.Scope == "all" || p.IsMine || request.Scope == "watched" && p.IsWatched) &&
            (request.Repo.Length == 0 || request.Repo == RepoRef.KeyFor(p.Org, p.Project, p.Repo)) &&
            terms.All(t => $"{p.Id} !{p.Id} {p.Title} {p.SourceBranch} {p.Repo} {p.Author.Name} {p.Author.UniqueName}"
                .Contains(t, StringComparison.OrdinalIgnoreCase)));
    }

    static MergeOrderMember MergeOrderMemberFor(PrView p) => new(p.Key, p.Id, p.IsFork, p.SourceBranch, p.TargetRef,
        p.MergeOrderSourceCommit, p.CurrentTargetCommit, p.MergeOrderIteration, p.MergeStrategy);

    internal void CheckMergeOrderMembers(MergeOrderRequest request, MergeOrderSelection selection, HashSet<string> omitted) =>
        CheckMergeOrderMembers(Current, _store.Current, request, selection, omitted);

    internal static void CheckMergeOrderMembers(Snapshot snapshot, AppSettings settings, MergeOrderRequest request,
        MergeOrderSelection selection, HashSet<string> omitted)
    {
        if (snapshot.Error is not null) throw new InvalidOperationException("Dashboard refresh failed.");
        var visible = MergeOrderView(snapshot, settings, request).Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var member in selection.Members)
        {
            if (omitted.Contains(member.Key)) continue;
            var pr = snapshot.Prs.SingleOrDefault(p => p.Key == member.Key);
            if (pr?.Error is not null || (pr is null && snapshot.IncompleteActiveRepos?.Contains(selection.RepoKey) == true &&
                !snapshot.Completed.Any(c => c.Key == member.Key)))
                throw new InvalidOperationException("The dashboard could not verify a selected PR.");
            if (pr is null || !pr.IsActive || pr.IsDraft || pr.IsIgnoredDraft || pr.IsHidden || settings.Hidden.Contains(pr.Key, StringComparer.OrdinalIgnoreCase))
            {
                omitted.Add(member.Key);
                continue;
            }
            if (Identity(pr) != selection.Group || RepoRef.KeyFor(pr.Org, pr.Project, pr.Repo) != selection.RepoKey ||
                string.IsNullOrEmpty(pr.CurrentSourceCommit) || string.IsNullOrEmpty(pr.CurrentTargetCommit))
                throw new InvalidOperationException("The repository, target or revision could not be verified.");
            if (!visible.Contains(member.Key)) { omitted.Add(member.Key); continue; }
            if (Group(pr, snapshot.DefaultBranches) != selection.Group || MergeOrderMemberFor(pr) != member ||
                !pr.CurrentSourceCommit.Equals(member.Head, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("A selected PR or target revision changed.");
        }
    }

    static MergeOrderGroup? Identity(PrView pr) =>
        Guid.TryParse(pr.ProjectId, out var project) && Guid.TryParse(pr.RepoId, out var repo) &&
        project != Guid.Empty && repo != Guid.Empty && !string.IsNullOrWhiteSpace(pr.Org)
            ? new(pr.Org.ToLowerInvariant(), project, repo, pr.TargetRef) : null;

    static string? DefaultBranch(JsonNode repo)
    {
        var value = S(repo["defaultBranch"]);
        return value.StartsWith("refs/heads/", StringComparison.Ordinal) && value.Length > "refs/heads/".Length ? value : null;
    }

    static MergeOrderGroup? Group(PrView pr, Dictionary<string, string> defaults) =>
        Identity(pr) is { } group && defaults.TryGetValue(RepoRef.KeyFor(pr.Org, pr.Project, pr.Repo), out var target) &&
        target == pr.TargetRef ? group : null;

    internal async Task<Dictionary<string, string>> ReadMergeOrderDefaultBranchesAsync(IEnumerable<PrView> active)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var entries = await Task.WhenAll(active.Where(p => !p.IsHidden)
            .GroupBy(p => RepoRef.KeyFor(p.Org, p.Project, p.Repo)).Select(async rows =>
        {
            var identity = Identity(rows.First());
            try { return (rows.Key, Branch: identity is null ? null : DefaultBranch(await ReadMergeOrderRepoAsync(identity, limit.Token))); }
            catch (Exception ex) when (ex is AdoException or InvalidDataException or HttpRequestException or JsonException or
                OperationCanceledException or InvalidOperationException)
            { return (rows.Key, Branch: (string?)null); }
        }));
        return entries.Where(e => e.Branch is not null).ToDictionary(e => e.Key, e => e.Branch!);
    }

    internal Task<PinnedPr> ReadMergeOrderPinAsync(PrView pr, CancellationToken ct) =>
        ExplainContext.ReadPinAsync(_ado, pr, ct, requireActive: true, ignoreDrafts: true, allowFork: true, verifyPreviewSource: false);

    internal Task<(string Url, string Authorization)> ReadMergeOrderRemoteAsync(PrView pr, MergeOrderGroup group, CancellationToken ct) =>
        ReadGitRemoteAsync(pr, group, requireDefault: true, ct);

    async Task<(string Url, string Authorization)> ReadGitRemoteAsync(PrView pr, MergeOrderGroup group, bool requireDefault, CancellationToken ct)
    {
        var repo = await ReadMergeOrderRepoAsync(group, ct);
        if (requireDefault) RequireDefaultBranch(repo, group);
        var configured = _store.Current.Repos.SingleOrDefault(r =>
            r.Key == $"{pr.Org}/{pr.Project}/{pr.Repo}".ToLowerInvariant());
        if (configured is null) throw new InvalidOperationException("The repository is no longer configured.");
        var url = CheckMergeOrderRemote(configured, S(repo["remoteUrl"]), group);
        return (url, await _ado.GetGitAuthorizationAsync(ct));
    }

    internal async Task VerifyMergeOrderDefaultBranchAsync(MergeOrderGroup group, CancellationToken ct) =>
        RequireDefaultBranch(await ReadMergeOrderRepoAsync(group, ct), group);

    static void RequireDefaultBranch(JsonNode repo, MergeOrderGroup group)
    {
        if (DefaultBranch(repo) != group.Target)
            throw new InvalidDataException("ADO did not confirm the selected repository's default branch. Refresh Needs Human and retry.");
    }

    async Task<JsonNode> ReadMergeOrderRepoAsync(MergeOrderGroup group, CancellationToken ct)
    {
        var repo = await _ado.GetAsync($"https://dev.azure.com/{Esc(group.Org)}/{group.Project:D}/_apis/git/repositories/{group.Repo:D}?api-version=7.1", ct);
        if (!Guid.TryParse(S(repo["id"]), out var repoId) || repoId != group.Repo ||
            !Guid.TryParse(S(repo["project"]?["id"]), out var projectId) || projectId != group.Project)
            throw new InvalidDataException("ADO did not confirm the selected Git remote identity.");
        return repo;
    }

    internal static string CheckMergeOrderRemote(RepoRef configured, string raw, MergeOrderGroup group)
    {
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.Host != "dev.azure.com" || !uri.IsDefaultPort || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            uri.UserInfo.Length != 0 && !uri.UserInfo.Equals(group.Org, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("ADO did not return an approved HTTPS Git remote.");
        var parts = uri.AbsolutePath.Trim('/').Split('/').Select(Uri.UnescapeDataString).ToArray();
        if (parts.Length != 4 || !parts[0].Equals(group.Org, StringComparison.OrdinalIgnoreCase) ||
            !(parts[1].Equals(configured.Project, StringComparison.OrdinalIgnoreCase) ||
                Guid.TryParse(parts[1], out var project) && project == group.Project) ||
            parts[2] != "_git" || !(parts[3].Equals(configured.Repo, StringComparison.OrdinalIgnoreCase) ||
                Guid.TryParse(parts[3], out var repo) && repo == group.Repo))
            throw new InvalidDataException("ADO's Git remote does not match the configured repository.");
        return new UriBuilder(uri) { UserName = "", Password = "" }.Uri.AbsoluteUri;
    }
}
