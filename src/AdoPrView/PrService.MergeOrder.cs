using System.IO;

namespace AdoPrView;

internal sealed record MergeOrderRequest(Guid RunId, string Lane, string Scope, string Query, string Repo,
    string[] Keys, string Strategy, string Image, bool AllowValidation);

internal sealed record MergeOrderGroup(string Org, Guid Project, Guid Repo, string Target);
internal sealed record MergeOrderMember(string Key, string Source, string Target, string? Head, string? Base, int? Iteration, string? Strategy);
internal sealed record MergeOrderSelection(MergeOrderGroup Group, MergeOrderMember[] Members);

public sealed partial class PrService
{
    internal (MergeOrderSelection Selection, PrView[] Prs) SelectMergeOrder(MergeOrderRequest request) =>
        SelectMergeOrder(Current, _store.Current, request);

    internal static (MergeOrderSelection Selection, PrView[] Prs) SelectMergeOrder(Snapshot snapshot,
        AppSettings settings, MergeOrderRequest request)
    {
        if (request.RunId == Guid.Empty || request.Lane != "needsHuman" || request.Scope is not ("all" or "mine" or "watched") ||
            request.Query is null or { Length: > 512 } || request.Repo is null or { Length: > 256 } ||
            request.Keys is not { Length: > 0 and <= MergeOrderService.MaxCandidates } ||
            request.Keys.Any(k => string.IsNullOrEmpty(k) || k.Length > 80))
            throw new InvalidOperationException($"Select up to {MergeOrderService.MaxCandidates} eligible PRs from one target in Needs Human. Narrow the filters if needed.");
        if (snapshot.Error is not null) throw new InvalidOperationException("Refresh Needs Human before analyzing merge order.");
        var hidden = settings.Hidden.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var terms = request.Query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var visible = snapshot.Prs.Where(p =>
            p.IsActive && !p.IsDraft && !p.IsIgnoredDraft && p.Lane == Lane.NeedsHuman && p.Error is null &&
            !p.IsHidden && !hidden.Contains(p.Key) &&
            (request.Scope == "all" || p.IsMine || request.Scope == "watched" && p.IsWatched) &&
            (request.Repo.Length == 0 || request.Repo == RepoRef.KeyFor(p.Org, p.Project, p.Repo)) &&
            terms.All(t => $"{p.Id} !{p.Id} {p.Title} {p.SourceBranch} {p.Repo} {p.Author.Name} {p.Author.UniqueName}"
                .Contains(t, StringComparison.OrdinalIgnoreCase))).ToArray();
        var first = visible.SingleOrDefault(p => p.Key == request.Keys[0]);
        if (first is null || Group(first) is not { } group)
            throw new InvalidOperationException("The selected PR is no longer eligible or has no verified target. Refresh and retry.");
        var prs = visible.Where(p => Group(p) == group).OrderBy(p => p.Key, StringComparer.Ordinal).ToArray();
        if (!prs.Select(p => p.Key).SequenceEqual(request.Keys.Order(StringComparer.Ordinal)))
            throw new InvalidOperationException("The visible Needs Human group changed. Refresh and retry.");
        return (new(group, prs.Select(p => new MergeOrderMember(p.Key, p.SourceBranch, p.TargetRef, p.MergeOrderSourceCommit,
            p.CurrentTargetCommit, p.MergeOrderIteration, p.MergeStrategy)).ToArray()), prs);
    }

    static MergeOrderGroup? Group(PrView pr) =>
        Guid.TryParse(pr.ProjectId, out var project) && Guid.TryParse(pr.RepoId, out var repo) &&
        pr.TargetRef.StartsWith("refs/heads/", StringComparison.Ordinal)
            ? new(pr.Org.ToLowerInvariant(), project, repo, pr.TargetRef) : null;

    internal Task<PinnedPr> ReadMergeOrderPinAsync(PrView pr, CancellationToken ct) =>
        ExplainContext.ReadPinAsync(_ado, pr, ct, requireActive: true, ignoreDrafts: true, allowFork: true, verifyPreviewSource: false);

    internal async Task<(string Url, string Authorization)> ReadMergeOrderRemoteAsync(PrView pr, MergeOrderGroup group, CancellationToken ct)
    {
        var repo = await _ado.GetAsync($"https://dev.azure.com/{group.Org}/{group.Project:D}/_apis/git/repositories/{group.Repo:D}?api-version=7.1", ct);
        if (!Guid.TryParse(S(repo["id"]), out var repoId) || repoId != group.Repo ||
            !Guid.TryParse(S(repo["project"]?["id"]), out var projectId) || projectId != group.Project)
            throw new InvalidDataException("ADO did not confirm the selected Git remote identity.");
        var configured = _store.Current.Repos.SingleOrDefault(r =>
            r.Key == $"{pr.Org}/{pr.Project}/{pr.Repo}".ToLowerInvariant());
        if (configured is null) throw new InvalidOperationException("The repository is no longer configured.");
        var url = CheckMergeOrderRemote(configured, S(repo["remoteUrl"]), group);
        return (url, await _ado.GetGitAuthorizationAsync(ct));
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
