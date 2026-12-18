namespace AdoPrView;

public enum Lane { NeedsHuman = 0, Blocked = 1, Waiting = 2, Ready = 3 }

public sealed record Person(string Name, string? UniqueName, string? Id);

public sealed record Gate(string State, string Label, string? Detail = null);   // State: ok|fail|pending|human|warn|na

public sealed record PolicyView(
    string EvaluationId, string Kind, string Name, string Status, bool IsBlocking,
    int? BuildId, string? BuildUrl, bool IsExpired, bool IsAutomatedReview = false, string? StatusDescription = null,
    bool RequiresLatestApproval = false);

public sealed record FailedTask(string Name, string Path, string Result, int? LogId, List<string> Issues);

public sealed record FailedBuild(int BuildId, string Name, string Url, string? EvaluationId, List<FailedTask> Tasks, bool? IsBlocking = null);

public sealed record ThreadView(
    int Id, string Status, string Author, bool IsBot, bool IsAgency, string Content, int Replies,
    string? FilePath, int? Line, DateTimeOffset Updated, string Url);

public sealed record ReviewerView(string Name, int Vote, bool IsRequired, bool IsContainer, string? Id = null);

public sealed record ReviewVoteTarget(string ReviewerId, string SourceCommit, string TargetCommit, string SourceRef, string TargetRef, int IterationId, int Vote);
public sealed record ReviewVoteState(string ReviewerId, string ReviewerName, int? Vote, bool CanApprove, string Detail, ReviewVoteTarget? Target);
public sealed record ReviewVoteResult(bool Confirmed, bool AlreadyApproved, string Message, PrView Pr);

public sealed record AgencyView(string State, int? Iteration, int? CurrentIteration, string Detail);

internal enum MergeFreshness { Unverified, Earlier, Current }

public sealed class PrView
{
    public required string Key { get; init; }
    public required int Id { get; init; }
    public required string Title { get; init; }
    public required string Url { get; init; }
    public required string Org { get; init; }
    public required string Project { get; init; }
    public required string ProjectId { get; init; }
    public required string Repo { get; init; }
    public required string RepoId { get; init; }
    public string SourceBranch { get; init; } = "";
    public bool IsFork { get; init; }
    public string TargetBranch { get; init; } = "";
    public required Person Author { get; init; }
    public bool IsMine { get; init; }
    public bool IsWatched { get; set; }
    public bool IsHidden { get; init; }
    public bool IsActive { get; set; } = true;
    public ApprovalOffer? Approval { get; set; }
    public ReviewVoteState? ReviewVote { get; set; }
    public bool IsDraft { get; set; }
    public bool IsIgnoredDraft { get; set; }
    public DateTimeOffset Created { get; init; }
    public DateTimeOffset Updated { get; set; }
    public string Description { get; init; } = "";
    public string MergeStatus { get; set; } = "";
    public string? MergeFailure { get; set; }
    internal string? LastMergeSourceCommit { get; set; }
    internal string? LastMergeTargetCommit { get; set; }
    internal string? MergeEvaluationId { get; set; }
    internal Gate? LocalMerge { get; set; }
    public string? CurrentSourceCommit { get; internal set; }
    internal long? CurrentSourceRead { get; set; }
    public string? CurrentTargetCommit { get; set; }
    public long? CurrentTargetRead { get; internal set; }
    public string? MergeOrderSourceCommit { get; init; }
    public int? MergeOrderIteration { get; init; }
    public string TargetRef { get; init; } = "";
    public string? MergeCheckError { get; set; }
    public DateTimeOffset? MergeRecheckRequestedAt { get; set; }
    public bool MergeRecheckAwaitingEvidence { get; set; }
    // Observed ADO queued status, not client request state.
    public bool MergeRecheckPending { get; set; }
    public string? MergeRecheckError { get; set; }
    // Last failed re-check, kept so retry guidance can follow watch-list changes.
    internal string? MergeRecheckFailure { get; set; }
    internal DateTimeOffset MergeRecheckRetryAt { get; set; }
    internal bool MergeRecheckRetryEligible { get; set; }
    public string? AutoCompleteBy { get; init; }
    public string? MergeStrategy { get; init; }
    internal bool? AutoCompleteDeleteSourceBranch { get; init; }
    internal bool? AutoCompleteTransitionWorkItems { get; init; }
    public Lane Lane { get; set; }
    public List<string> Blockers { get; private set; } = new();
    public List<string> Waiting { get; private set; } = new();
    public List<string> HumanActions { get; private set; } = new();   // reviews | pop | autocomplete | publish
    public Dictionary<string, Gate> Gates { get; private set; } = new();
    public List<PolicyView> Policies { get; } = new();
    public List<FailedBuild> FailedBuilds { get; } = new();
    public List<ThreadView> Threads { get; } = new();
    public List<ReviewerView> Reviewers { get; } = new();
    public AgencyView? Agency { get; set; }
    public string? Error { get; set; }
    // Set only when an obtained ADO response says completed; never inferred from disappearance.
    internal DateTimeOffset? CompletedAt { get; set; }

    internal PrView CopyForMergeCheck()
    {
        var copy = (PrView)MemberwiseClone();
        copy.Blockers = [];
        copy.Waiting = [];
        copy.HumanActions = [];
        copy.Gates = [];
        return copy;
    }
}

// Read-only history row: deliberately not a PrView, so actions and Find never see it.
public sealed record CompletedPr(string Key, int Id, string Title, string Url, string Org, string Project, string Repo,
    string RepoId, Person Author, bool IsMine, bool IsHidden, DateTimeOffset Closed, string? ClosedBy)
{
    public bool IsWatched { get; set; }
}

public sealed record CompletedHistoryWarning(string Org, string Project, string Repo, string Message);

public sealed class Snapshot
{
    public long Revision { get; set; }
    public List<PrView> Prs { get; init; } = new();
    public DateTimeOffset? LastRefresh { get; init; }
    public bool Refreshing { get; init; }
    public string? Error { get; init; }
    public List<string> RepoErrors { get; init; } = new();
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string[]? IncompleteActiveRepos { get; init; }
    public Dictionary<string, string> DefaultBranches { get; init; } = new();
    public List<CompletedPr> Completed { get; init; } = new();
    public List<CompletedHistoryWarning> CompletedWarnings { get; init; } = new();
    public string? Me { get; init; }
    public string? MergeCheckStatus { get; init; }
    public long OrderRevision { get; init; }
    public ApprovalProviderInfo? ApprovalProvider { get; set; }
    public string? ApprovalProviderError { get; set; }
}

public sealed record MergeRecheckResult(bool Requested, string Message);
