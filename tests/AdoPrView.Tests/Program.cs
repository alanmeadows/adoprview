using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AdoPrView;

if (args is ["--video-discovery-test", var discoveryResource, var discoveryRoot, var discoveryVoice])
{
    await VideoPilot.DiscoverAsync(discoveryResource, discoveryRoot, discoveryVoice);
    return;
}

if (args is ["--video-speech-test", var speechResource, var speechRoot, var sampleVoice])
{
    await VideoPilot.SampleAsync(speechResource, speechRoot, sampleVoice);
    return;
}

if (args is ["--video-pilot", var repoRoot, var pilotRoot, var pilotResource, var pilotVoice])
{
    using var speech = new AzureSpeech();
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(40));
    var connection = await speech.SelectAsync(pilotResource, pilotVoice, timeout.Token);
    var result = await VideoPilot.RunAsync(repoRoot, pilotRoot, new AzureSpeechVoice(speech, () => connection), timeout.Token);
    if (result.Status != "completed") Environment.ExitCode = 1;
    return;
}

if (args is ["--video-model-check", var modelCheckRoot])
{
    await VideoPilot.CheckModelAsync(modelCheckRoot);
    return;
}

if (args is ["--video-playback", var inputVideo, var playbackRoot])
{
    await VideoPlaybackProbe.RunAsync(inputVideo, playbackRoot);
    return;
}

if (args is ["--diagnostics-probe", var diagnosticRoot, var mode])
{
    var log = new AppDiagnostics(diagnosticRoot, _ => Environment.Exit(9));
    log.RegisterProcessHandlers();
    Console.WriteLine("diagnostics-probe-ready");
    if (mode == "hang") await Task.Delay(Timeout.InfiniteTimeSpan);
    if (mode == "early-exit") Environment.Exit(7);
    if (mode == "unobserved")
    {
        AppDiagnosticsTests.CreateUnobservedTask();
        GC.Collect();
        GC.WaitForPendingFinalizers();
    }
    log.Complete("probe-returned");
    return;
}

const string BotId = "00000000-0000-4000-8000-0000000000b0";
var bot = new ReviewBotSettings { Name = "Review bot", AuthorId = BotId };
var tests = 0;

PrView Pr(string repo = "sample-repo", string org = "contoso", string project = "Sample", int id = 123,
    string mergeStatus = "succeeded", string? autoCompleteBy = "Offline", bool draft = false, bool hidden = false, bool active = true, bool mine = true) => new()
{
    Key = $"repo-id:{id}", Id = id, Title = "Offline PR", Url = "https://dev.azure.com/offline",
    Org = org, Project = project, ProjectId = "project-id", Repo = repo, RepoId = "repo-id",
    Author = new("Offline", null, null), IsMine = mine,
    MergeStatus = mergeStatus, AutoCompleteBy = autoCompleteBy, IsDraft = draft, IsHidden = hidden, IsActive = active,
    CurrentSourceCommit = new string('a', 40), LastMergeSourceCommit = new string('a', 40),
    CurrentTargetCommit = new string('b', 40), LastMergeTargetCommit = new string('b', 40),
    Agency = new("clean", 1, 1, "Clean offline review"),
};
PolicyView Policy(string kind, string status, bool automaticReview = false, string? description = null, bool blocking = true, bool requiresLatestApproval = false) =>
    new("offline", kind, kind, status, blocking, null, null, false, automaticReview, description, requiresLatestApproval);
bool AwaitingAdoCompletion(PrView pr) => pr.Lane == Lane.Waiting && pr.Waiting.SequenceEqual(new[] { PrService.AutoCompleteWaiting });
void Check([System.Diagnostics.CodeAnalysis.DoesNotReturnIf(false)] bool condition, string message)
{
    if (!condition) throw new Exception(message);
}
async Task Test(string name, Func<Task> run)
{
    var filter = Environment.GetEnvironmentVariable("ADOPRVIEW_TEST_FILTER");
    if (!string.IsNullOrEmpty(filter) && !filter.Split('|').Any(part => name.Contains(part, StringComparison.OrdinalIgnoreCase))) return;
    await run();
    Console.WriteLine("PASS " + name);
    tests++;
}
for (var mask = 1; mask < 8; mask++)
{
    var combination = mask;
    await Test("review / PoP / auto-complete human-only combination " + combination, () =>
    {
        var pr = Pr(autoCompleteBy: (combination & 4) != 0 ? null : "Offline");
        if ((combination & 1) != 0) pr.Policies.Add(Policy("review", "queued"));
        if ((combination & 2) != 0) pr.Policies.Add(Policy("pop", "rejected"));
        PrService.Classify(pr);
        Check(pr.Lane == Lane.NeedsHuman && pr.Waiting.Count == 0 && pr.Blockers.Count == 0, "Human-only PR did not enter Needs Human");
        Check(pr.HumanActions.Contains("reviews") == ((combination & 1) != 0), "Wrong reviewer action");
        Check(pr.HumanActions.Contains("pop") == ((combination & 2) != 0), "Wrong PoP action");
        Check(pr.HumanActions.Contains("autocomplete") == ((combination & 4) != 0), "Wrong auto-complete action");
        if ((combination & 1) != 0) Check(pr.Gates["reviews"].State == "human", "Reviewer gate is not human");
        return Task.CompletedTask;
    });
}

foreach (var (status, label) in new[] { ("failure", "Failed"), ("rejectedByPolicy", "Rejected"), ("conflicts", "Conflicts") })
    await Test("merge classifier gives terminal " + status + " precedence over local pending", () =>
    {
        var pr = Pr(mergeStatus: status, autoCompleteBy: null);
        pr.MergeRecheckPending = true;
        if (status != "conflicts") pr.LastMergeTargetCommit = new string('c', 40);
        pr.MergeFailure = "Offline failure";
        PrService.Classify(pr);
        Check(pr.Lane == Lane.Blocked && pr.Waiting.Count == 0 && pr.Gates["merge"].Label == label,
            "Local accepted-request state masked an observed terminal problem");
        return Task.CompletedTask;
    });

await Test("merge classifier retains stale warning without hiding human-only actions", () =>
{
    var pr = Pr(autoCompleteBy: null);
    pr.LastMergeTargetCommit = new string('c', 40);
    pr.Policies.Add(Policy("pop", "rejected"));
    PrService.Classify(pr);
    Check(pr.Lane == Lane.NeedsHuman && pr.Waiting.Count == 0 && pr.Gates["merge"].Label == "Unverified" &&
        pr.Gates["merge"].State == "warn" && pr.HumanActions.Count == 2, "Earlier preview was treated as clean or running");
    return Task.CompletedTask;
});

foreach (var status in new[] { "queued", "notSet", "" })
{
    foreach (var action in new[] { "reviews", "pop", "autocomplete", "publish" })
        await Test($"merge {status} permits human action {action} immediately without claiming Clean", () =>
        {
            var pr = Pr(mergeStatus: status, autoCompleteBy: action == "autocomplete" ? null : "Offline",
                draft: action == "publish");
            if (action is "reviews" or "pop") pr.Policies.Add(Policy(action == "reviews" ? "review" : "pop", "rejected"));
            PrService.Classify(pr);
            Check(pr.Lane == Lane.NeedsHuman && pr.HumanActions.Contains(action) && pr.Waiting.Count == 0 &&
                pr.Gates["merge"].Label == (status == "queued" ? "Queued" : "Unknown") &&
                pr.Gates["merge"].State != "ok", "Merge uncertainty hid human attention or was called clean");
            return Task.CompletedTask;
        });
    await Test($"merge {status} with no human action is not Ready", () =>
    {
        var pr = Pr(mergeStatus: status);
        PrService.Classify(pr);
        Check(pr.Lane == Lane.Waiting && pr.Waiting.Count == 1 && pr.HumanActions.Count == 0 &&
            pr.Gates["merge"].State != "ok", "Unverified merge without human work was called ready");
        return Task.CompletedTask;
    });
}

await Test("merge trigger timestamp and obsolete local pending cannot mask an observed succeeded result", () =>
{
    var pr = Pr(autoCompleteBy: null);
    pr.MergeRecheckPending = true;
    pr.MergeRecheckRequestedAt = DateTimeOffset.UtcNow;
    PrService.Classify(pr);
    Check(pr.Lane == Lane.NeedsHuman && pr.Waiting.Count == 0 && pr.Gates["merge"].Label == "Clean",
        "Request bookkeeping invented a running merge evaluation");
    return Task.CompletedTask;
});

foreach (var kind in new[] { "build", "status", "agency" })
    await Test($"merge uncertainty does not hide genuine pending {kind} work", () =>
    {
        var pr = Pr(mergeStatus: "queued", autoCompleteBy: null);
        if (kind == "agency") pr.Agency = new("pending", 1, 1, "Offline review is running");
        else pr.Policies.Add(Policy(kind, "running"));
        PrService.Classify(pr);
        Check(pr.Lane == Lane.Waiting && pr.Waiting.Count == 1 && pr.HumanActions.Contains("autocomplete"),
            "Human actions bypassed other machine work");
        return Task.CompletedTask;
    });

foreach (var status in new[] { "queued", "running", "rejected" })
    await Test("native reviewer policy " + status + " is a human approval requirement", () =>
    {
        var pr = Pr();
        pr.Policies.Add(Policy("review", status));
        PrService.Classify(pr);
        Check(pr.Lane == Lane.NeedsHuman, "Reviewer approval incorrectly treated as automation");
        return Task.CompletedTask;
    });

foreach (var description in new[]
{
    "Owner approval: Missing Approvals",
    "Ownership Enforcer: Owner approval is stale. Please review recent updates and reapprove.",
    "Latest iteration sign-off - Waiting on reviewer(s) to approve on latest iteration.",
    "Latest iteration sign-off - Additional human sign-off is required on the latest iteration.",
})
    foreach (var status in new[] { "queued", "running", "rejected" })
        await Test("review enforcement " + status + " awaiting approval is human: " + description, () =>
        {
            var pr = Pr();
            pr.Policies.Add(Policy("review", status, automaticReview: true, description));
            PrService.Classify(pr);
            Check(pr.Lane == Lane.NeedsHuman && pr.Gates["reviews"].State == "human" && pr.Waiting.Count == 0, "Known human wait treated as running automation");
            return Task.CompletedTask;
        });

foreach (var (kind, status) in new[] { ("build", "queued"), ("build", "running"), ("status", "running"), ("review", "queued"), ("review", "running") })
    await Test(kind + " automation " + status + " keeps human actions in Waiting", () =>
    {
        var pr = Pr(autoCompleteBy: null);
        pr.Policies.Add(Policy("review", "queued"));
        pr.Policies.Add(Policy(kind, status, automaticReview: kind == "review", description: "Processing"));
        PrService.Classify(pr);
        Check(pr.Lane == Lane.Waiting && pr.HumanActions.Contains("reviews"), "Automated wait lost precedence");
        return Task.CompletedTask;
    });

await Test("pending review bot remains Waiting with human approval outstanding", () =>
{
    var pr = Pr();
    pr.Policies.Add(Policy("review", "queued"));
    pr.Agency = new("pending", 1, 1, "review bot reviewing iteration #1");
    PrService.Classify(pr);
    Check(pr.Lane == Lane.Waiting && pr.HumanActions.Contains("reviews"), "In-progress review bot lost its wait");
    return Task.CompletedTask;
});

foreach (var needsApproval in new[] { false, true })
    await Test("completed partial review bot is a coverage warning, human approval needed: " + needsApproval, () =>
    {
        var pr = Pr();
        if (needsApproval) pr.Policies.Add(Policy("review", "queued"));
        pr.Agency = new("partial", 1, 1, "review bot completed with partial coverage");
        PrService.Classify(pr);
        Check(needsApproval ? pr.Lane == Lane.NeedsHuman && pr.Waiting.Count == 0 : AwaitingAdoCompletion(pr), "Completed partial review kept PR waiting on automation");
        Check(pr.Gates["agency"].State == "warn" && pr.Gates["agency"].Label == "Partial", "Coverage warning was lost or treated as running");
        return Task.CompletedTask;
    });

await Test("partial review bot does not hide a running build", () =>
{
    var pr = Pr();
    pr.Policies.Add(Policy("build", "running"));
    pr.Agency = new("partial", 1, 1, "review bot completed with partial coverage");
    PrService.Classify(pr);
    Check(pr.Lane == Lane.Waiting && pr.Waiting.Count == 1 && pr.Waiting[0].StartsWith("Build"), "Partial review changed genuine automation waits");
    return Task.CompletedTask;
});

JsonNode BotThreads(params string[] comments) => new JsonObject
{
    ["value"] = new JsonArray(comments.Select((content, i) => (JsonNode)new JsonObject
    {
        ["id"] = i + 1, ["status"] = "active",
        ["comments"] = new JsonArray(new JsonObject
        {
            ["commentType"] = "text", ["content"] = content,
            ["author"] = new JsonObject { ["id"] = BotId, ["displayName"] = "Review bot" },
        }),
    }).ToArray()),
};
JsonNode BotIterations(int current) => new JsonObject
{
    ["value"] = new JsonArray(new JsonObject { ["id"] = current, ["sourceRefCommit"] = new JsonObject { ["commitId"] = "current" } }),
};

await Test("current-iteration partial marker parses as completed and moves review-only PR to Needs Human", () =>
{
    var pr = Pr();
    pr.Policies.Add(Policy("review", "queued"));
    PrService.ParseThreads(pr, BotThreads("Iteration #1 **Partial review**"), BotIterations(1), "current", bot);
    PrService.Classify(pr);
    Check(pr.Agency?.State == "partial" && pr.Agency.Detail.Contains("completed with partial coverage"), "Partial marker not parsed as terminal coverage warning");
    Check(pr.Lane == Lane.NeedsHuman && pr.Waiting.Count == 0, "Parsed partial review still waits");
    return Task.CompletedTask;
});

await Test("initial partial review remains completed across later ADO updates", () =>
{
    var pr = Pr();
    pr.Policies.Add(Policy("review", "queued"));
    var threads = BotThreads("Iteration #1 **Partial review**");
    threads["value"]![0]!["status"] = "closed";
    PrService.ParseThreads(pr, threads, BotIterations(7), "current", bot);
    PrService.Classify(pr);
    Check(pr.Agency?.State == "partial" && pr.Lane == Lane.NeedsHuman && pr.Waiting.Count == 0, "ADO updates incorrectly started a new review bot wait");
    Check(pr.Agency.Iteration == 1 && pr.Agency.CurrentIteration == 7 && pr.Gates["agency"].State == "warn", "Review iteration or coverage warning was lost");
    return Task.CompletedTask;
});

foreach (var (marker, expected) in new[] { ("No issues found", "clean"), ("Blocking", "addressed"), ("Suggestion", "addressed") })
    await Test("initial review bot " + marker + " outcome persists through iteration seven", () =>
    {
        var pr = Pr();
        var threads = BotThreads("Iteration #1 **" + marker + "**");
        threads["value"]![0]!["status"] = "fixed";
        PrService.ParseThreads(pr, threads, BotIterations(7), "current", bot);
        PrService.Classify(pr);
        Check(pr.Agency?.State == expected && AwaitingAdoCompletion(pr), "Recorded review bot result became an imaginary in-progress run");
        Check(pr.Agency.Detail.Contains("updates do not trigger another Review bot review"), "Later updates are not explained");
        return Task.CompletedTask;
    });

await Test("observed PR needs only PoP and human sign-off after its initial finding was resolved", () =>
{
    var pr = Pr(id: 4242);
    pr.Policies.Add(Policy("build", "approved"));
    pr.Policies.Add(Policy("review", "approved"));
    pr.Policies.Add(Policy("review", "queued", requiresLatestApproval: true));
    pr.Policies.Add(Policy("review", "queued", true, "Owner approval: Missing Approvals"));
    pr.Policies.Add(Policy("review", "rejected", true, "Latest iteration sign-off - Additional human sign-off is required on the latest iteration."));
    pr.Policies.Add(Policy("pop", "rejected"));
    pr.Reviewers.Add(new("Earlier Reviewer", 10, false, false, "00000000-0000-4000-8000-0000000000c1"));
    var threads = BotThreads("Iteration #1 **Blocking** Initial finding");
    threads["value"]![0]!["status"] = "fixed";
    PrService.ParseThreads(pr, threads, BotIterations(7), "current", bot);
    PrService.Classify(pr);
    Check(pr.Lane == Lane.NeedsHuman && pr.Blockers.Count == 0 && pr.Waiting.Count == 0, "Observed PR remains misclassified");
    Check(pr.HumanActions.Order().SequenceEqual(new[] { "pop", "reviews" }), "Observed PR human actions do not match ADO");
    Check(pr.Agency?.State == "addressed" && pr.Gates["agency"].Label == "Addressed", "Resolved initial review bot finding still appears Reviewing");
    return Task.CompletedTask;
});

await Test("open initial review bot finding still blocks even with a newer clean review", () =>
{
    var pr = Pr();
    PrService.ParseThreads(pr, BotThreads("Iteration #1 **Blocking** Initial finding", "Iteration #7 **No issues found**"), BotIterations(7), "current", bot);
    PrService.Classify(pr);
    Check(pr.Agency?.State == "findings" && pr.Lane == Lane.Blocked && pr.Gates["comments"].State == "ok", "Older review bot finding was hidden or mislabeled as an ordinary comment");
    Check(pr.Agency.Detail.StartsWith("1 open Review bot finding"), "Non-finding summary was counted as an open finding");
    return Task.CompletedTask;
});

await Test("partial coverage warning survives resolution of the run's findings", () =>
{
    var pr = Pr();
    var threads = BotThreads("Iteration #1 **Partial review**", "Iteration #1 **Blocking** Initial finding");
    threads["value"]![1]!["status"] = "fixed";
    PrService.ParseThreads(pr, threads, BotIterations(7), "current", bot);
    PrService.Classify(pr);
    Check(pr.Agency?.State == "partial" && pr.Gates["agency"].State == "warn" && AwaitingAdoCompletion(pr), "Resolved findings erased the partial-coverage warning");
    return Task.CompletedTask;
});

foreach (var report in new[] { "", "Iteration #1 An unrecognized review bot message" })
    await Test("unreported review bot coverage warns without inventing a running job: " + report, () =>
    {
        var pr = Pr();
        pr.Policies.Add(Policy("pop", "rejected"));
        PrService.ParseThreads(pr, report.Length == 0 ? BotThreads() : BotThreads(report), BotIterations(7), "current", bot);
        PrService.Classify(pr);
        Check(pr.Agency?.State == (report.Length == 0 ? "none" : "unknown") && pr.Gates["agency"].State == "warn", "Unreported coverage is not visible as a warning");
        Check(pr.Lane == Lane.NeedsHuman && pr.Waiting.Count == 0, "Absence of a report was treated as active automation");
        return Task.CompletedTask;
    });

await Test("a newer observed clean review replaces an older partial result", () =>
{
    var pr = Pr();
    PrService.ParseThreads(pr, BotThreads("Iteration #1 **Partial review**", "Iteration #3 **No issues found**"), BotIterations(7), "current", bot);
    PrService.Classify(pr);
    Check(pr.Agency?.State == "clean" && pr.Agency.Iteration == 3 && AwaitingAdoCompletion(pr), "A later actual review outcome was ignored");
    return Task.CompletedTask;
});

await Test("a review bot reply does not hide an unresolved human thread", () =>
{
    var pr = Pr();
    var threads = BotThreads("A human question");
    threads["value"]![0]!["comments"]![0]!["author"] = new JsonObject { ["id"] = "human", ["displayName"] = "Human reviewer" };
    threads["value"]![0]!["comments"]!.AsArray().Add(new JsonObject
    {
        ["author"] = new JsonObject { ["id"] = BotId },
        ["content"] = "Iteration #1 **No issues found**", ["commentType"] = "text",
    });
    PrService.ParseThreads(pr, threads, BotIterations(7), "current", bot);
    PrService.Classify(pr);
    Check(pr.Threads.Count == 1 && !pr.Threads[0].IsAgency && pr.Gates["comments"].State == "fail" && pr.Lane == Lane.Blocked, "review bot reply hid the human's thread");
    return Task.CompletedTask;
});

foreach (var configured in new ReviewBotSettings?[] { null, new() { Name = "Unused", AuthorId = "  " } })
    await Test("unconfigured review bot creates no gate, warning, wait or hidden thread: " + (configured is null ? "absent" : "blank"), () =>
    {
        var pr = Pr();
        pr.Policies.Add(Policy("pop", "rejected"));
        PrService.ParseThreads(pr, BotThreads("Iteration #1 **Blocking** Finding from an unconfigured author"), BotIterations(1), "current", configured);
        PrService.Classify(pr);
        Check(pr.Agency?.State == "na" && pr.Gates["agency"].State == "na", "Unconfigured bot manufactured a gate");
        Check(pr.Waiting.Count == 0 && pr.Threads.Count == 1 && !pr.Threads[0].IsAgency, "Unconfigured bot changed waits or thread ownership");
        Check(pr.Lane == Lane.Blocked && pr.Gates["comments"].State == "fail", "Ordinary unresolved thread was not counted");
        return Task.CompletedTask;
    });

await Test("open findings still block when current review bot run is partial", () =>
{
    var pr = Pr();
    PrService.ParseThreads(pr, BotThreads("Iteration #1 **Partial review**", "Iteration #1 **Blocking** Fix this issue"), BotIterations(1), "current", bot);
    PrService.Classify(pr);
    Check(pr.Agency?.State == "findings" && pr.Lane == Lane.Blocked, "Partial coverage hid open findings");
    return Task.CompletedTask;
});

foreach (var vote in new[] { -10, -5 })
    await Test("reviewer vote " + vote + " remains Blocked, not a missing +1", () =>
    {
        var pr = Pr();
        pr.Reviewers.Add(new("Reviewer", vote, true, false));
        pr.Policies.Add(Policy("review", "queued"));
        PrService.Classify(pr);
        Check(pr.Lane == Lane.Blocked && pr.Gates["reviews"].State == "fail", "Rejecting vote treated as a simple approval wait");
        return Task.CompletedTask;
    });

await Test("Waiting for author alone blocks a watched PR until the optional vote clears", () =>
{
    var pr = Pr(mine: false);
    pr.IsWatched = true;
    pr.Reviewers.Add(new("Optional", -5, false, false));
    PrService.Classify(pr);
    Check(pr.Lane == Lane.Blocked && pr.Blockers.Single() == "Waiting for author: Optional" &&
        pr.Gates["reviews"] == new Gate("fail", "Waiting for author", "Optional"), "Optional reviewer hold was not explicit");

    pr.IsDraft = pr.IsIgnoredDraft = true;
    PrService.Classify(pr);
    Check(pr.Lane == Lane.Waiting && pr.Blockers.Count == 0 && pr.Gates.Count == 0, "Hold overrode ignored draft");
    pr.IsIgnoredDraft = false;
    PrService.Classify(pr);
    Check(pr.Lane == Lane.Blocked, "Monitored draft lost reviewer hold");

    pr.Reviewers[0] = pr.Reviewers[0] with { Vote = 0 };
    PrService.Classify(pr);
    Check(pr.Lane == Lane.NeedsHuman && pr.Blockers.Count == 0 && pr.Gates["reviews"].State == "ok" &&
        pr.HumanActions.SequenceEqual(["publish"]), "Cleared optional vote still blocks publication");
    return Task.CompletedTask;
});

await Test("Waiting for author leads mixed failures until the last hold clears", () =>
{
    var pr = Pr(mergeStatus: "conflicts");
    pr.Policies.Add(Policy("build", "rejected"));
    pr.Reviewers.AddRange([new("Rejector", -10, true, false), new("Required", -5, true, false), new("Group", -5, false, true)]);
    PrService.Classify(pr);
    Check(pr.Lane == Lane.Blocked && pr.Blockers.Take(2).SequenceEqual(["Waiting for author: Required", "Waiting for author: Group"]) &&
        pr.Blockers.Contains("Rejected by Rejector") && pr.Blockers.Contains("Build failed: build") && pr.Blockers.Any(b => b.StartsWith("Merge conflicts")),
        "Reviewer holds or other blockers were hidden");
    Check(pr.Gates["reviews"].Label == "Waiting for author" && pr.Gates["reviews"].Detail!.Contains("Rejected by Rejector"),
        "Mixed review votes lost the hold or rejection");

    pr.Reviewers.RemoveAt(1);
    PrService.Classify(pr);
    Check(pr.Blockers[0] == "Waiting for author: Group", "Remaining reviewer hold was lost");
    pr.Reviewers[1] = pr.Reviewers[1] with { Vote = 10 };
    PrService.Classify(pr);
    Check(pr.Lane == Lane.Blocked && pr.Gates["reviews"].Label == "Rejected" && pr.Blockers.Count == 3,
        "Clearing the last hold did not restore the other blockers");
    return Task.CompletedTask;
});

foreach (var (kind, status) in new[] { ("build", "rejected"), ("status", "rejected"), ("review", "broken"), ("review", "rejected") })
    await Test(kind + " failed automation " + status + " remains Blocked", () =>
    {
        var pr = Pr(autoCompleteBy: null);
        pr.Policies.Add(Policy(kind, status, automaticReview: kind == "review", description: "Automation failed"));
        PrService.Classify(pr);
        Check(pr.Lane == Lane.Blocked, "Failure was moved to a human-only lane");
        return Task.CompletedTask;
    });

foreach (var status in new[] { "running", "queued", "rejected", "broken" })
    await Test("optional pipelines do not hide human actions: " + status, () =>
    {
        foreach (var kind in new[] { "build", "status", "review" })
        foreach (var hasRequiredBuild in new[] { false, true })
        {
            var pr = Pr(autoCompleteBy: null);
            if (hasRequiredBuild) pr.Policies.Add(Policy("build", "approved"));
            pr.Policies.Add(Policy(kind, status, automaticReview: kind == "review", blocking: false));
            pr.Policies.Add(Policy("pop", "rejected"));
            PrService.Classify(pr);
            Check(pr.Lane == Lane.NeedsHuman && pr.Blockers.Count == 0 && pr.Waiting.Count == 0 &&
                pr.HumanActions.Contains("pop") && pr.Gates["build"].State == (hasRequiredBuild ? "ok" : "na"),
                "Optional pipeline changed lane, build gate or PoP availability");
            Check(pr.Gates["checks"].State == "na" && pr.Gates["reviews"].State == "ok",
                "Optional status/review automation manufactured a gate");
        }
        return Task.CompletedTask;
    });

foreach (var status in new[] { "running", "queued", "rejected", "broken" })
    await Test("optional pipelines preserve required pipeline precedence: " + status, () =>
    {
        var pr = Pr(autoCompleteBy: null);
        pr.Policies.Add(Policy("build", status));
        pr.Policies.Add(Policy("build", "rejected", blocking: false));
        pr.Policies.Add(Policy("build", "running", blocking: false));
        PrService.Classify(pr);
        var failed = status is "rejected" or "broken";
        Check(pr.Lane == (failed ? Lane.Blocked : Lane.Waiting) && pr.Gates["build"].State == (failed ? "fail" : "pending") &&
            pr.Blockers.Count == (failed ? 1 : 0) && pr.Waiting.Count == (failed ? 0 : 1),
            "Optional noise changed the required pipeline's outcome");
        return Task.CompletedTask;
    });

foreach (var blocker in new[] { "conflict", "review", "thread", "bot", "required check" })
    await Test("optional pipelines preserve nonpipeline blocker: " + blocker, () =>
    {
        var pr = Pr(autoCompleteBy: null);
        pr.Policies.Add(Policy("build", "approved"));
        pr.Policies.Add(Policy("build", "rejected", blocking: false));
        if (blocker == "conflict") pr.MergeStatus = "conflicts";
        if (blocker == "review") pr.Reviewers.Add(new("Reviewer", -10, true, false));
        if (blocker == "thread") pr.Threads.Add(new(1, "active", "Reviewer", false, false, "Fix", 0, null, null, DateTimeOffset.UtcNow, "#"));
        if (blocker == "bot") pr.Agency = new("findings", 1, 1, "Open finding");
        if (blocker == "required check") pr.Policies.Add(Policy("status", "rejected"));
        PrService.Classify(pr);
        Check(pr.Lane == Lane.Blocked && pr.Blockers.Count == 1 && pr.Waiting.Count == 0 && pr.Gates["build"].State == "ok",
            "Passed required build and optional failure concealed another blocker");
        return Task.CompletedTask;
    });

await Test("only required no-vote reviewers create a human action", () =>
{
    foreach (var required in new[] { false, true })
    {
        var pr = Pr();
        pr.Reviewers.Add(new("Reviewer", 0, required, false));
        pr.Policies.Add(Policy("review", "queued", blocking: false));
        PrService.Classify(pr);
        Check(required ? pr.Lane == Lane.NeedsHuman : AwaitingAdoCompletion(pr), "Wrong handling of optional/required reviewer");
    }
    return Task.CompletedTask;
});

await Test("observed reviewer statuses enter Needs Human after partial or clean review bot completion", () =>
{
    foreach (var agency in new[] { "partial", "clean" })
    {
        var pr = Pr();
        pr.Policies.Add(Policy("review", "queued"));
        pr.Policies.Add(Policy("review", "queued", true, "Owner approval: Missing Approvals"));
        pr.Policies.Add(Policy("review", "running", true, "Latest iteration sign-off - Waiting on reviewer(s) to approve on latest iteration."));
        pr.Policies.Add(Policy("build", "approved"));
        pr.Policies.Add(Policy("pop", "approved"));
        pr.Agency = new(agency, 1, 1, agency == "partial" ? "review bot completed with partial coverage on iteration #1" : "No issues on iteration #1");
        PrService.Classify(pr);
        Check(pr.Lane == Lane.NeedsHuman, "Observed review-only conditions misclassified");
        Check(pr.Gates["reviews"].State == "human", "Reviewer gate lost its human action");
    }
    Check(System.Text.Json.JsonSerializer.Serialize(Lane.NeedsHuman, Bridge.Json) == "\"needsHuman\"", "Bridge enum and UI lane key differ");
    return Task.CompletedTask;
});

Snapshot Snap(params PrView[] prs) => new() { Prs = prs.ToList(), LastRefresh = DateTimeOffset.UtcNow };
await Test("initial baseline and unchanged human rows create no arrival notifications", () =>
{
    var human = Pr(); human.Lane = Lane.NeedsHuman;
    Check(!PrService.GetLaneChanges(new Snapshot(), Snap(human)).Any(), "Initial baseline would sound");
    Check(!PrService.GetLaneChanges(Snap(human), Snap(human)).Any(), "Unchanged human row would sound");
    return Task.CompletedTask;
});

await Test("new and transitioned human PRs are detected, including single refresh during full refresh", () =>
{
    var waiting = Pr(); waiting.Lane = Lane.Waiting;
    var human = Pr(); human.Lane = Lane.NeedsHuman;
    var newHuman = Pr(id: 456, mine: false); newHuman.IsWatched = true; newHuman.Lane = Lane.NeedsHuman;
    var changes = PrService.GetLaneChanges(Snap(waiting), Snap(human, newHuman)).ToList();
    Check(changes.Count == 2 && changes.All(c => c.Pr.Lane == Lane.NeedsHuman), "Human arrivals missing");
    Check(changes.Single(c => c.Pr.Id == 123).Previous == Lane.Waiting && changes.Single(c => c.Pr.Id == 456).Previous is null, "Wrong prior lanes");
    var midRefresh = new Snapshot { Prs = [human], LastRefresh = DateTimeOffset.UtcNow, Refreshing = true };
    Check(PrService.GetLaneChanges(Snap(waiting), midRefresh).Count() == 1, "Single-PR transition lost during full refresh");
    return Task.CompletedTask;
});

await Test("lane changes on PRs by unwatched authors never notify", () =>
{
    var waiting = Pr(mine: false); waiting.Lane = Lane.Waiting;
    var human = Pr(mine: false); human.Lane = Lane.NeedsHuman;
    var arrival = Pr(id: 456, mine: false); arrival.Lane = Lane.NeedsHuman;
    Check(!PrService.GetLaneChanges(Snap(waiting), Snap(human, arrival)).Any(), "Unwatched author's lane change would notify");
    return Task.CompletedTask;
});

await Test("hidden and error rows do not create arrival notifications", () =>
{
    var hidden = Pr(hidden: true); hidden.Lane = Lane.NeedsHuman;
    var error = Pr(id: 456); error.Lane = Lane.NeedsHuman; error.Error = "Offline error";
    Check(!PrService.GetLaneChanges(Snap(), Snap(hidden, error)).Any(), "Hidden/error rows would sound");
    return Task.CompletedTask;
});

await Test("ignored drafts never create arrivals and publication restores notification eligibility", () =>
{
    var ignored = Pr(); ignored.IsDraft = true; ignored.IsIgnoredDraft = true; ignored.Lane = Lane.NeedsHuman;
    var human = Pr(); human.Lane = Lane.NeedsHuman;
    Check(!PrService.GetLaneChanges(Snap(human), Snap(ignored)).Any(), "Returning to ignored draft notified");
    Check(PrService.GetLaneChanges(Snap(ignored), Snap(human)).Count() == 1, "Publication did not restore arrivals");
    return Task.CompletedTask;
});

await Test("notice drain suppresses queued drafts, stale lanes, hidden and error rows", () =>
{
    foreach (var suppressed in new[] { "draft", "setting", "hidden", "error", "lane", "removed" })
    {
        var human = Pr(hidden: suppressed == "hidden"); human.Lane = Lane.NeedsHuman;
        var pending = new Dictionary<string, Lane> { [human.Key] = Lane.NeedsHuman };
        if (suppressed == "draft") { human.IsDraft = true; human.IsIgnoredDraft = true; }
        if (suppressed == "setting") human.IsDraft = true;
        if (suppressed == "error") human.Error = "Offline";
        if (suppressed == "lane") human.Lane = Lane.Blocked;
        var delivery = MainWindow.DrainNotices(suppressed == "removed" ? [] : [human], pending,
            new AppSettings { IgnoreDrafts = suppressed == "setting" }, false);
        Check(delivery.Notices.Length == 0 && !delivery.PlayHumanSound && pending.Count == 0, "Stale queued notice escaped: " + suppressed);
    }
    return Task.CompletedTask;
});

await Test("notice drain retains Sound control and consumes muted arrivals without replay", () =>
{
    var human = Pr(); human.Lane = Lane.NeedsHuman;
    foreach (var sound in new[] { false, true })
    foreach (var headless in new[] { false, true })
    {
        var pending = new Dictionary<string, Lane> { [human.Key] = Lane.NeedsHuman };
        var settings = new AppSettings { Sound = sound };
        var delivery = MainWindow.DrainNotices([human], pending, settings, headless);
        Check(delivery.Notices.Length == 1 && delivery.PlayHumanSound == (sound && !headless), "Sound controls changed");
        settings.Sound = true;
        Check(!MainWindow.DrainNotices([human], pending, settings, false).PlayHumanSound, "Consumed arrival replayed");
    }
    return Task.CompletedTask;
});

foreach (var notifications in new[] { false, true })
foreach (var sound in new[] { false, true })
await Test($"chime and close-to-tray are independent: notifications={notifications}, sound={sound}", () =>
{
    var settings = new AppSettings { Notifications = notifications, Sound = sound };
    var human = Pr(); human.Lane = Lane.NeedsHuman;
    var pending = new Dictionary<string, Lane> { [human.Key] = human.Lane };
    var delivery = MainWindow.DrainNotices([human], pending, settings, headlessCapture: false);
    Check(delivery.PlayHumanSound == sound && delivery.Notices.Length == 1 && pending.Count == 0,
        "Tray notifications changed chime eligibility or consumed the notice incorrectly");
    Check(MainWindow.ShouldKeepInTray(settings, false, false, System.Windows.WindowState.Normal) == notifications &&
        MainWindow.ShouldKeepInTray(settings, false, false, System.Windows.WindowState.Maximized) == notifications,
        "Sound changed normal close-to-tray behavior");
    Check(!MainWindow.ShouldKeepInTray(settings, true, false, System.Windows.WindowState.Normal) &&
        !MainWindow.ShouldKeepInTray(settings, false, true, System.Windows.WindowState.Normal) &&
        !MainWindow.ShouldKeepInTray(settings, false, false, System.Windows.WindowState.Minimized),
        "Explicit exit, headless or minimized-close behavior changed");
    pending[human.Key] = human.Lane;
    Check(!MainWindow.DrainNotices([human], pending, settings, headlessCapture: true).PlayHumanSound, "Headless capture would play sound");
    return Task.CompletedTask;
});

await Test("queued human arrivals use the current mute setting at delivery without replaying on unmute", () =>
{
    var human = Pr(); human.Lane = Lane.NeedsHuman;
    var settings = new AppSettings { Notifications = true, Sound = true };
    var pending = new Dictionary<string, Lane> { [human.Key] = human.Lane };
    settings.Sound = false;
    var delivery = MainWindow.DrainNotices([human], pending, settings, headlessCapture: false);
    Check(!delivery.PlayHumanSound && delivery.Notices.Length == 1 && settings.Notifications, "Queued mute suppressed the tray notice or played sound");
    settings.Sound = true;
    Check(!MainWindow.DrainNotices([human], pending, settings, headlessCapture: false).PlayHumanSound, "Unmute replayed a consumed arrival");
    settings.Sound = false;
    pending[human.Key] = human.Lane;
    settings.Sound = true;
    Check(MainWindow.DrainNotices([human], pending, settings, headlessCapture: false).PlayHumanSound, "Queued unmute did not use the current sound setting");
    human.Lane = Lane.Blocked; pending[human.Key] = human.Lane;
    Check(!MainWindow.DrainNotices([human], pending, settings, headlessCapture: false).PlayHumanSound, "Blocked arrival played the human chime");
    pending[human.Key] = Lane.NeedsHuman;
    Check(MainWindow.DrainNotices([human], pending, settings, headlessCapture: false).Notices.Length == 0, "Stale queued lane produced a notification");
    return Task.CompletedTask;
});

await Test("queued chimes coalesce and discard hidden, error and removed arrivals", () =>
{
    var human = Pr(); human.Lane = Lane.NeedsHuman;
    var another = Pr(id: 456); another.Lane = Lane.NeedsHuman;
    var pending = new Dictionary<string, Lane> { [human.Key] = human.Lane, [another.Key] = another.Lane };
    var delivery = MainWindow.DrainNotices([human, another], pending, new AppSettings(), headlessCapture: false);
    Check(delivery.PlayHumanSound && delivery.Notices.Length == 2 && pending.Count == 0, "Arrivals were not coalesced");
    pending[human.Key] = human.Lane; pending[another.Key] = another.Lane; pending["removed"] = Lane.NeedsHuman;
    human = Pr(hidden: true); human.Lane = Lane.NeedsHuman; another.Error = "Offline error";
    delivery = MainWindow.DrainNotices([human, another], pending, new AppSettings(), headlessCapture: false);
    Check(!delivery.PlayHumanSound && delivery.Notices.Length == 0 && pending.Count == 0, "Ineligible arrivals were delivered or retained");
    return Task.CompletedTask;
});

await Test("custom chime is an original, non-clipping mono PCM wave under one second", () =>
{
    var wave = HumanAttentionSound.CreateWave();
    Check(Encoding.ASCII.GetString(wave, 0, 4) == "RIFF" && Encoding.ASCII.GetString(wave, 8, 8) == "WAVEfmt ", "Invalid wave header");
    Check(BitConverter.ToInt32(wave, 4) == wave.Length - 8 && BitConverter.ToInt32(wave, 40) == wave.Length - 44, "Invalid wave length");
    Check(BitConverter.ToInt16(wave, 20) == 1 && BitConverter.ToInt16(wave, 22) == 1 && BitConverter.ToInt16(wave, 34) == 16, "Not mono 16-bit PCM");
    var duration = (wave.Length - 44) / (double)BitConverter.ToInt32(wave, 28);
    Check(duration > 0.6 && duration < 1, "Unexpected chime duration");
    var peak = Enumerable.Range(0, (wave.Length - 44) / 2).Max(i => Math.Abs((int)BitConverter.ToInt16(wave, 44 + i * 2)));
    Check(peak > 1000 && peak < short.MaxValue / 3, "Silent or excessively loud/clipped chime");
    Check(wave.SequenceEqual(HumanAttentionSound.CreateWave()), "Chime is not stable");
    if (args.Contains("--preview-chime"))
    {
        using var player = new System.Media.SoundPlayer(new MemoryStream(wave));
        player.PlaySync();
        Console.WriteLine("Played the custom Needs Human chime once through the Windows audio API.");
    }
    return Task.CompletedTask;
});

await AdoClientTests.Run(Test);
await MergeChecksTests.Run(Test);
await MergeOrderTests.Run(Test);
await ReviewerVoteTests.Run(Test);
await ApprovalProviderTests.Run(Test);
await SettingsTests.Run(Test);
await ThemeTests.Run(Test);
await ReviewBotScopeTests.Run(Test);
await BuildCacheScopeTests.Run(Test);
await CopilotSourceTests.Run(Test);
await CopilotRunTests.Run(Test);
await CopilotPreflightTests.Run(Test);
await CopilotRecoveryTests.Run(Test);
await PopPaneTests.Run(Test);
await AutoCompleteTests.Run(Test);
await ExplainTests.Run(Test);
await InvestigationTests.Run(Test);
await VideoTests.Run(Test);
await AzureSpeechTests.Run(Test);
await AppDiagnosticsTests.Run(Test);
await NativeActionTests.Run(Test);
await CopilotPreparationTests.Run(Test);
await UpdateTests.Run(Test);

Console.WriteLine($"{tests} offline tests passed. No live HTTP or approval requests were made.");

sealed class FakeHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
{
    public int Calls { get; private set; }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        return respond(request);
    }
}
