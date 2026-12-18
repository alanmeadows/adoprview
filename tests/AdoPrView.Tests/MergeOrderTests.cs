using System.Diagnostics;
using System.IO;
using System.Text;
using AdoPrView;

internal static class MergeOrderTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    static T Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T ex) { return ex; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}");
    }

    internal static async Task Run(Func<string, Func<Task>, Task> test)
    {
        await test("merge order accepts only an exact schema permutation", () =>
        {
            var schema = MergeOrderModel.Schema;
            var array = schema.GetProperty("properties").GetProperty("order");
            Check(!schema.GetProperty("additionalProperties").GetBoolean() && schema.GetProperty("required")[0].GetString() == "order" &&
                array.EnumerateObject().Count() == 2 && array.GetProperty("type").GetString() == "array" &&
                array.GetProperty("items").GetProperty("type").GetString() == "string",
                "The Copilot schema must leave array length and uniqueness checks to ParseOrder");
            string[] ids = ["p1", "p2"];
            Check(MergeOrderModel.ParseOrder("""{"order":["p2","p1"]}""", ids)?.SequenceEqual(["p2", "p1"]) == true, "Valid proposal rejected");
            foreach (var output in new[] { """{"order":["p1","p1"]}""", """{"order":["p1","p3"]}""",
                """{"order":["p1"]}""", """{"order":["p1",2]}""", """{"order":["p1","p2"],"extra":true}""", "not JSON" })
                Check(MergeOrderModel.ParseOrder(output, ids) is null, "Invalid proposal accepted: " + output);
            return Task.CompletedTask;
        });
        await test("merge order explains five pinned conflicts and two dependents without running Go", async () =>
        {
            var candidates = Enumerable.Range(1, 7).Select(i =>
                new MergeOrderCandidate($"p{i}", $"key:{i}", $"H{i}", "root", "squash", true)).ToArray();
            var rows = new Dictionary<string, MergeOrderRow>();
            var attempts = new List<string>();
            var git = new TrialGit((tip, head) =>
            {
                Check(tip == "root", "Conflict advanced the cumulative tip");
                attempts.Add(head);
                return new(null, "conflict");
            }, (a, b) => (a, b) is ("H1", "H6") or ("H1", "H7") or ("H2", "H7"));
            var stages = new List<string>();
            var result = await MergeOrderService.PlanAndTrialAsync("root", candidates, rows, git,
                new TrialValidator(_ => throw new InvalidOperationException("Unexpected Go validation")),
                (_, _, _) => throw new InvalidOperationException("Unexpected proposal"), (_, _, _) => { }, _ => { }, default,
                onStage: stages.Add);
            Check(!result.GoStarted && result.GitOnlyReason is null && result.Order.Length == 0 &&
                result.Planner == "notRun" && result.PlannerReason is null && stages.SequenceEqual(["comparing"]),
                "Conflict-only run attempted Go verification or Copilot");
            Check(attempts.SequenceEqual(["H1", "H2", "H3", "H4", "H5"]) &&
                rows.Values.Count(r => r is { Status: "conflict", TargetStatus: "conflict", ConflictAfterStep: 0 } && r.Detail.Contains("pinned target")) == 5 &&
                rows["key:6"] is { Status: "blocked", BlockedBy: ["key:1"] } &&
                rows["key:7"] is { Status: "blocked", BlockedBy: ["key:1", "key:2"] },
                "Incorrect conflict or unmet ancestor evidence");
        });
        await test("merge order reports planning timeout without implying a merge conflict", async () =>
        {
            var rows = new Dictionary<string, MergeOrderRow>();
            var git = new TrialGit((_, _) => throw new InvalidOperationException("Unexpected trial"), paths: async token =>
            {
                await Task.Delay(Timeout.Infinite, token);
                return [];
            });
            using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                await MergeOrderService.PlanAndTrialAsync("root", [new("p1", "a", "A", "root", "squash", true)], rows, git,
                    new TrialValidator(_ => throw new InvalidOperationException("Unexpected Go check")),
                    (_, _, _) => throw new InvalidOperationException("Unexpected proposal"), (_, _, _) => { }, _ => { },
                    guard.Token, planningTimeout: TimeSpan.FromMilliseconds(20));
                throw new InvalidOperationException("Planning timeout returned an order");
            }
            catch (InvalidOperationException ex)
            {
                Check(ex.Message.Contains("planning timed out before merge trials") && rows.Count == 0,
                    "Inconclusive planning was reported as merge evidence");
            }
        });
        await test("merge order keeps twelve root comparisons separate from the cumulative trial budget", async () =>
        {
            var candidates = Enumerable.Range(1, 12).Select(i =>
                new MergeOrderCandidate($"p{i}", $"key:{i}", $"H{i}", "root", "squash", true)).ToArray();
            var proposal = System.Text.Json.JsonSerializer.Serialize(new { order = candidates.Select(c => c.Id) });
            var rows = new Dictionary<string, MergeOrderRow>();
            var attempts = new HashSet<(string Tip, string Head)>();
            var git = new TrialGit((tip, head) =>
            {
                Check(attempts.Add((tip, head)), "Repeated a cached Git merge on an unchanged tip");
                return head == "H1" ? new(null, "conflict") : new(tip + "/" + head, "merged");
            });
            var result = await MergeOrderService.PlanAndTrialAsync("root", candidates, rows, git,
                new TrialValidator(_ => throw new InvalidOperationException("Go called after fallback"), new("unavailable", "no Go")),
                (_, _, _) => Task.FromResult(proposal), (_, _, _) => { }, _ => { }, default);
            Check(result.Order.SequenceEqual(candidates.Skip(1).Select(c => c.Key)) &&
                result.Order.All(key => rows[key].Status == "gitOnly") &&
                rows["key:1"] is { Status: "conflict", TargetStatus: "conflict", ConflictAfterStep: 11 },
                $"Only {result.Order.Length} of 11 clean peers ranked, or the conflict was not retried on the last prefix");
            Check(attempts.Contains(("root/H2/H3/H4/H5/H6/H7/H8/H9/H10/H11", "H12")), "Last rank reused the wrong tip");

            rows.Clear();
            var checks = 0;
            await MergeOrderService.PlanAndTrialAsync("root", candidates, rows,
                new TrialGit((tip, head) => new(tip + "/" + head, "merged")), new TrialValidator(commit =>
                {
                    if (commit != "root") checks++;
                    return commit.EndsWith("/H1") || commit.EndsWith("/H2") ? new("checkFailed", "fixture") : new("passed", "");
                }), (_, _, _) => Task.FromResult(proposal), (_, _, _) => { }, _ => { }, default);
            Check(checks == 24, $"Expected exactly 24 cumulative Go checks under retry pressure, saw {checks}");
        });
        await test("merge order completes long clean sequences and bounds proposals and retries", async () =>
        {
            var candidates = Enumerable.Range(1, 48).Select(i =>
                new MergeOrderCandidate($"p{i}", $"key:{i}", $"H{i}", "root", "squash", true)).ToArray();
            var rows = new Dictionary<string, MergeOrderRow>();
            var trials = 0;
            var git = new TrialGit((tip, head) => new(tip + "/" + head, "merged"),
                (before, after) => before == "H48" && after == "H1");
            var result = await MergeOrderService.PlanAndTrialAsync("root", candidates, rows, git,
                new TrialValidator(_ => new("passed", "")), (_, _, _) => throw new Exception("Unexpected proposal"),
                (_, _, n) => trials = n, _ => { }, default);
            Check(result.Planner == "fallback" && result.PlannerReason?.Contains("PR pairs") == true &&
                result.Order.SequenceEqual(candidates.Skip(1).Append(candidates[0]).Select(c => c.Key)) &&
                trials == 48 && rows.Values.All(row => row.Status == "passed"),
                "Large local plan lost a clean step, ignored ancestry or requested an oversized proposal");

            rows.Clear();
            var subset = candidates.Take(14).ToArray();
            result = await MergeOrderService.PlanAndTrialAsync("root", subset, rows, git,
                new TrialValidator(commit => commit.EndsWith("/H1") || commit.EndsWith("/H2")
                    ? new("checkFailed", "fixture") : new("passed", "")),
                (ids, _, _) => Task.FromResult(System.Text.Json.JsonSerializer.Serialize(new { order = ids })),
                (_, _, n) => trials = n, _ => { }, default);
            Check(result.Planner == "copilot" && trials == 28, "14 PRs did not receive a bounded, scaled retry budget");
        });
        await test("merge order compares target and prefix conflicts without eliminating a viable later merge", async () =>
        {
            MergeOrderCandidate[] candidates = [new("p1", "a", "A", "root", "squash", true),
                new("p2", "b", "B", "root", "squash", true), new("p3", "c", "C", "root", "squash", true)];
            var git = new TrialGit((tip, head) => (tip, head) is ("root", "B") or ("rootAB", "C")
                ? new(null, "conflict") : new(tip + head, "merged"));
            var rows = new Dictionary<string, MergeOrderRow>();
            var result = await MergeOrderService.PlanAndTrialAsync("root", candidates, rows, git,
                new TrialValidator(_ => new("passed", "")), (_, _, _) => throw new InvalidOperationException("private response"),
                (_, _, _) => { }, _ => { }, default);
            Check(result.PlannerReason == "Copilot could not provide a proposal." && result.Order.SequenceEqual(["a", "b"]) &&
                rows["b"] is { Status: "passed", TargetStatus: "conflict" } &&
                rows["c"] is { Status: "conflict", TargetStatus: "merged", ConflictAfterStep: 2 },
                "Target-only evidence incorrectly determined the cumulative outcome or the raw model error was shown");
        });
        await test("merge order uses exact target identity and current eligible membership", () =>
        {
            var project = Guid.NewGuid();
            var repo = Guid.NewGuid();
            var otherRepo = Guid.NewGuid();
            PrView Pr(string key, Guid repoId, string target, Lane lane = Lane.NeedsHuman, bool draft = false, string org = "fixture") => new()
            {
                Key = key, Id = int.Parse(key), ProjectId = project.ToString(), RepoId = repoId.ToString(),
                Org = org, Project = "Sample", Repo = "shared-name", TargetRef = "refs/heads/" + target,
                Title = "Synthetic change", Author = new("Fixture", null, null), Url = "", Lane = lane, IsDraft = draft,
            };
            var snapshot = new Snapshot { Prs = [Pr("1", repo, "trunk"), Pr("2", otherRepo, "main", org: "other"), Pr("3", repo, "main"),
                Pr("4", repo, "trunk", Lane.Waiting), Pr("5", repo, "trunk", draft: true), Pr("6", repo, "trunk")],
                DefaultBranches = new() { ["fixture/sample/shared-name"] = "refs/heads/trunk", ["other/sample/shared-name"] = "refs/heads/main" } };
            var request = new MergeOrderRequest(Guid.NewGuid(), "needsHuman", "all", "", "fixture/sample/shared-name", ["1", "6"]);
            var selection = PrService.SelectMergeOrder(snapshot, new(), request).Selection;
            Check(selection.Group.Repo == repo && selection.Group.Target == "refs/heads/trunk" &&
                selection.Members.Select(p => p.Key).SequenceEqual(["1", "6"]), "Wrong target group or membership");
            Reject<InvalidOperationException>(() => PrService.SelectMergeOrder(snapshot, new(), request with { Repo = "" }));
            Reject<InvalidOperationException>(() => PrService.SelectMergeOrder(snapshot, new(), request with { Repo = "other/sample/shared-name" }));
            Reject<InvalidOperationException>(() => PrService.SelectMergeOrder(snapshot, new(), request with { Keys = ["1"] }));
            foreach (var excluded in new[] { "3", "4", "5" })
                Reject<InvalidOperationException>(() => PrService.SelectMergeOrder(snapshot, new(), request with { Keys = ["1", excluded, "6"] }));
            Reject<InvalidOperationException>(() => PrService.SelectMergeOrder(snapshot, new(), request with { Lane = "" }));
            snapshot.DefaultBranches.Remove(request.Repo);
            Reject<InvalidOperationException>(() => PrService.SelectMergeOrder(snapshot, new(), request));
            snapshot.DefaultBranches[request.Repo] = "refs/heads/trunk";
            snapshot.Prs[0].Lane = Lane.Waiting;
            Reject<InvalidOperationException>(() => PrService.SelectMergeOrder(snapshot, new(), request));

            var mapping = new RepoRef { Org = "fixture", Project = "Sample", Repo = "shared-name" };
            var url = PrService.CheckMergeOrderRemote(mapping, "https://fixture@dev.azure.com/fixture/Sample/_git/shared-name", selection.Group);
            Check(url == "https://dev.azure.com/fixture/Sample/_git/shared-name", "Did not strip ADO's username");
            Reject<InvalidDataException>(() => PrService.CheckMergeOrderRemote(mapping, "https://dev.azure.com/fixture/Sample/_git/someone-else", selection.Group));
            Reject<InvalidDataException>(() => PrService.CheckMergeOrderRemote(mapping, "https://dev.azure.com.example.test/fixture/Sample/_git/shared-name", selection.Group));
            return Task.CompletedTask;
        });
        await test("merge order validates a full run of eligible keys in displayed order, not native order", () =>
        {
            var project = Guid.NewGuid().ToString();
            var repo = Guid.NewGuid().ToString();
            PrView Pr(int id, bool draft = false, string? repoId = null) => new()
            {
                Key = $"{repoId ?? repo}:{id}", Id = id, ProjectId = project, RepoId = repoId ?? repo, Org = "fixture", Project = "demo",
                Repo = "repo", TargetRef = "refs/heads/trunk", Title = "Synthetic change",
                Author = new("Fixture", null, null), Url = "", Lane = Lane.NeedsHuman, IsDraft = draft,
            };
            var snapshot = new Snapshot { Prs = Enumerable.Range(1, 14).Select(i => Pr(i)).ToList(),
                DefaultBranches = new() { ["fixture/demo/repo"] = "refs/heads/trunk" } };
            var keys = snapshot.Prs.AsEnumerable().Reverse().Select(pr => pr.Key).ToArray();
            snapshot.Prs.Insert(1, Pr(15, draft: true));
            var request = new MergeOrderRequest(Guid.NewGuid(), "needsHuman", "all", "", "", keys[..12]);
            var (selection, prs) = PrService.SelectMergeOrder(snapshot, new(), request);
            Check(selection.Members.Select(m => m.Key).SequenceEqual(request.Keys) && prs.Select(p => p.Key).SequenceEqual(request.Keys),
                "Native selection or pinning reordered the visible prefix");
            foreach (string[] invalid in new[] { keys[..11], keys[..13], keys, [.. keys[..11], keys[0]],
                [.. keys[..11], Pr(15).Key], [.. keys[..11], Pr(16).Key] })
                Reject<InvalidOperationException>(() => PrService.SelectMergeOrder(snapshot, new(), request with { Keys = invalid }));
            foreach (var size in new[] { 14, int.MaxValue })
            {
                var settings = new AppSettings { MergeOrderRunSize = size };
                Reject<InvalidOperationException>(() => PrService.SelectMergeOrder(snapshot, settings, request));
                var all = PrService.SelectMergeOrder(snapshot, settings, request with { Keys = keys });
                Check(all.Prs.Select(p => p.Key).SequenceEqual(keys), "Did not select all eligible PRs at the larger setting");
            }
            snapshot.Prs.Add(Pr(16, repoId: Guid.NewGuid().ToString()));
            Reject<InvalidOperationException>(() => PrService.SelectMergeOrder(snapshot, new(), request));
            return Task.CompletedTask;
        });
        await test("merge order checks original members without adding new PRs or mistaking failed reads for removals", () =>
        {
            var project = Guid.NewGuid().ToString();
            var repo = Guid.NewGuid().ToString();
            var other = Guid.NewGuid().ToString();
            PrView Pr(int id, string name = "repo", string? repoId = null) => new()
            {
                Key = $"{repo}:{id}", Id = id, ProjectId = project, RepoId = repoId ?? repo, Org = "fixture", Project = "demo",
                Repo = name, TargetRef = "refs/heads/main", SourceBranch = "change-" + id, Title = "Synthetic change",
                Author = new("Fixture", null, null), Url = "", Lane = Lane.NeedsHuman, MergeOrderIteration = 1,
                CurrentSourceCommit = new string('b', 40), MergeOrderSourceCommit = new string('b', 40),
                CurrentTargetCommit = new string('a', 40),
            };
            var a = Pr(1); var b = Pr(2); var c = Pr(3);
            var snapshot = new Snapshot { Prs = [a,b,c], DefaultBranches = new()
                { ["fixture/demo/repo"] = a.TargetRef, ["fixture/demo/other"] = a.TargetRef } };
            var request = new MergeOrderRequest(Guid.NewGuid(), "needsHuman", "all", "", "", [a.Key,b.Key,c.Key]);
            var selection = PrService.SelectMergeOrder(snapshot, new(), request).Selection;
            snapshot.Prs.AddRange([Pr(4), Pr(5, "other", other)]);
            b.Lane = Lane.Blocked;
            snapshot.Prs.Remove(c);
            Reject<InvalidOperationException>(() => PrService.SelectMergeOrder(snapshot, new(), request));
            var omitted = new HashSet<string>();
            PrService.CheckMergeOrderMembers(snapshot, new(), request, selection, omitted);
            Check(omitted.SetEquals([b.Key,c.Key]), "A moved or absent PR was not excluded from final checks");
            void RejectSnapshot(Snapshot current) =>
                Reject<InvalidOperationException>(() => PrService.CheckMergeOrderMembers(current, new(), request, selection, []));
            RejectSnapshot(new Snapshot { Prs = snapshot.Prs, DefaultBranches = snapshot.DefaultBranches,
                IncompleteActiveRepos = ["fixture/demo/repo"] });
            b.Error = "Detail unavailable";
            RejectSnapshot(snapshot);
            b.Error = null;
            a.CurrentSourceCommit = null;
            RejectSnapshot(snapshot);
            a.CurrentSourceCommit = new string('c', 40);
            RejectSnapshot(snapshot);
            snapshot.Prs[0] = Pr(1, repoId: other);
            RejectSnapshot(snapshot);
            return Task.CompletedTask;
        });
        await test("merge order falls back and retries only from validated cumulative prefixes", async () =>
        {
            var calls = new List<string>();
            var git = new TrialGit((tip, head) =>
            {
                calls.Add(tip + "/" + head);
                return head == "C" ? new(null, "conflict") : new(tip + head, "merged");
            });
            var validation = new TrialValidator(commit => commit == "rootA" ? new("checkFailed", "fixture check failure") : new("passed", "fixture pass"));
            MergeOrderCandidate[] candidates = [new("p1", "a", "A", "root", "squash", true),
                new("p2", "b", "B", "root", "squash", true), new("p3", "c", "C", "root", "noFastForward", false)];
            var rows = new Dictionary<string, MergeOrderRow>();
            var result = await MergeOrderService.PlanAndTrialAsync("root", candidates, rows, git, validation,
                (_, _, _) => Task.FromResult("""{"order":["p1","p1","p3"]}"""), (_, _, _) => { }, _ => { }, CancellationToken.None);
            Check(result.Planner == "fallback" && result.PlannerReason?.Contains("exactly once") == true &&
                result.Order.SequenceEqual(["b", "a"]), "Wrong fallback prefix");
            Check(calls.SequenceEqual(["root/A", "root/B", "root/C", "rootB/A", "rootBA/C"]) &&
                rows["c"] is { Status: "conflict", ConflictAfterStep: 2 } && rows["c"].Detail.Contains("after step 2"),
                "A failed compile wrongly advanced the tip or was not retried");
            rows.Clear();
            result = await MergeOrderService.PlanAndTrialAsync("root", candidates, rows, git,
                new TrialValidator(commit => commit is "root" or "rootB" ? new("passed", "fixture pass") : new("unavailable", "deps missing")),
                (_, _, _) => Task.FromResult("""{"order":["p2","p1","p3"]}"""), (_, _, _) => { }, _ => { }, CancellationToken.None);
            Check(result.Planner == "copilot" && result.GitOnlyReason == "Cumulative step 2: deps missing" && result.Order.SequenceEqual(["b", "a"]) &&
                rows["b"].Status == "passed" && rows["a"].Status == "gitOnly" && rows["c"].Status == "conflict",
                "Git-only fallback lost the Go-passed prefix or ranked a conflict");
        });
        await test("merge order falls back from prepare or baseline outcomes without calling Go again", async () =>
        {
            MergeOrderCandidate[] candidates = [
                new("p1", "a", "A", "root", "squash", true),
                new("p2", "b", "B", "root", "squash", true),
                new("p3", "c", "C", "root", "squash", true),
                new("p4", "d", "D", "root", "squash", true),
            ];
            foreach (var stage in new[] { "prepare", "baseline" })
            foreach (var status in new[] { "unavailable", "notChecked" })
            {
                var calls = new List<string>();
                var notifications = new List<string>();
                var git = new TrialGit((tip, head) =>
                {
                    calls.Add(tip + "/" + head);
                    return head switch { "C" => new(null, "conflict"), "D" => new(null, "unverified"), _ => new(tip + head, "merged") };
                });
                var rows = new Dictionary<string, MergeOrderRow>();
                var unavailable = new MergeOrderCheck(status, $"{stage} {status}");
                var reason = (stage == "baseline" ? "Target baseline: " : "") + unavailable.Detail;
                var result = await MergeOrderService.PlanAndTrialAsync("root", candidates, rows, git,
                    new TrialValidator(commit => commit == "root" && stage == "baseline" ? unavailable :
                        throw new InvalidOperationException("Go was called after fallback"), stage == "prepare" ? unavailable : null),
                    (_, _, _) => Task.FromResult("""{"order":["p1","p2","p3","p4"]}"""), (_, _, _) => { }, _ => { }, default,
                    notifications.Add);
                Check(result.GitOnlyReason == reason && result.Order.SequenceEqual(["a", "b"]) &&
                    calls.Contains("rootA/B") && notifications.SequenceEqual([reason]),
                    "Baseline fallback did not run cumulative Git simulation");
                Check(rows["a"].Status == "gitOnly" && rows["b"].Status == "gitOnly" &&
                    rows["a"].Detail.Contains("Go vet not verified: " + reason) &&
                    rows["c"].Status == "conflict" && rows["d"].Status == "unverified", "Fallback mislabeled steps");
            }
            var steps = new List<string>();
            try
            {
                await MergeOrderService.PlanAndTrialAsync("root", candidates, [], new TrialGit((_, _) =>
                    { steps.Add("git"); return new("prospective", "merged"); }),
                    new TrialValidator(commit => { steps.Add(commit); return new("checkFailed", "real baseline failure"); }),
                    (_, _, _) => Task.FromResult(""), (_, _, _) => { }, _ => { }, default);
                throw new InvalidOperationException("Baseline failure was ignored");
            }
            catch (InvalidOperationException ex)
            {
                Check(steps.SequenceEqual(["git", "git", "git", "git", "root"]) && ex.Message == "Target baseline: real baseline failure No ranks were assigned.",
                    "A real baseline failure used Git-only fallback");
            }
        });
        await test("merge order preserves Go failures and Go-passed steps after mid-plan fallback", async () =>
        {
            foreach (var status in new[] { "unavailable", "notChecked" })
            foreach (var fallbackOnKnownFailure in new[] { false, true })
            {
                var calls = new List<string>();
                var git = new TrialGit((tip, head) => new(tip + head, "merged"), (before, after) => before == "A" && after == "E");
                var validator = new TrialValidator(commit =>
                {
                    calls.Add(commit);
                    if (commit == "root") return new("passed", "baseline passed");
                    if (commit.EndsWith('A') && (!fallbackOnKnownFailure || commit == "rootA"))
                        return new("checkFailed", "known Go failure");
                    if (commit.EndsWith('B')) return new("passed", "Go vet passed");
                    if (commit.EndsWith('A') || commit.EndsWith('C')) return new(status, "fixture validator stopped");
                    throw new InvalidOperationException("Go was called after mid-plan fallback");
                });
                MergeOrderCandidate[] candidates = [
                    new("p1", "a", "A", "root", "squash", false),
                    new("p2", "b", "B", "root", "squash", false),
                    new("p3", "c", "C", "root", "squash", false),
                    new("p4", "d", "D", "root", "squash", false),
                    new("p5", "e", "E", "root", "squash", false),
                ];
                var rows = new Dictionary<string, MergeOrderRow>();
                var result = await MergeOrderService.PlanAndTrialAsync("root", candidates, rows, git, validator,
                    (_, _, _) => Task.FromResult("""{"order":["p1","p2","p3","p4","p5"]}"""), (_, _, _) => { }, _ => { }, default);
                Check(result.Order.SequenceEqual(["b", "c", "d"]) && result.GitOnlyReason == "Cumulative step 2: fixture validator stopped" &&
                    calls.SequenceEqual(fallbackOnKnownFailure ? ["root", "rootA", "rootB", "rootBA"] : ["root", "rootA", "rootB", "rootBA", "rootBC"]),
                    "Wrong fallback prefix or extra Go calls");
                Check(rows["a"].Status == "checkFailed" && rows["b"].Status == "passed" &&
                    rows["c"].Status == "gitOnly" && rows["d"].Status == "gitOnly" && rows["e"] is { Status: "blocked", BlockedBy: ["a"] },
                    "Fallback promoted a known Go failure or blurred the Go-passed prefix");
            }
        });
        await test("merge order progress counts Go-passed steps separately from Git simulations", async () =>
        {
            foreach (int? passedBeforeFallback in new int?[] { null, 0, 1, 3 })
            {
                var trace = new List<(int Verified, int Simulated, int Trials)>();
                var downgraded = new List<(int Verified, int Simulated, int Trials)>();
                var checks = 0;
                var validator = new TrialValidator(commit =>
                {
                    if (passedBeforeFallback is null) throw new InvalidOperationException("Go was called after initial fallback");
                    if (commit == "root") return new("passed", "baseline passed");
                    if (++checks <= passedBeforeFallback) return new("passed", "fixture pass");
                    if (checks == passedBeforeFallback + 1) return new("notChecked", "fixture timeout");
                    throw new InvalidOperationException("Go was called again after a timeout");
                }, passedBeforeFallback is null ? new("unavailable", "fixture missing Go") : null);
                MergeOrderCandidate[] candidates = [
                    new("p1", "a", "A", "root", "squash", false),
                    new("p2", "b", "B", "root", "squash", false),
                    new("p3", "c", "C", "root", "squash", false),
                ];
                var rows = new Dictionary<string, MergeOrderRow>();
                var result = await MergeOrderService.PlanAndTrialAsync("root", candidates, rows,
                    new TrialGit((tip, head) => new(tip + head, "merged")), validator,
                    (_, _, _) => Task.FromResult("""{"order":["p1","p2","p3"]}"""),
                    (verified, simulated, trials) => trace.Add((verified, simulated, trials)), _ => { }, default,
                    _ => downgraded.Add(trace.Count == 0 ? (0, 0, 0) : trace[^1]));
                var passed = passedBeforeFallback ?? 0;
                Check(result.Order.SequenceEqual(["a", "b", "c"]) &&
                    trace.SequenceEqual(Enumerable.Range(0, 3).Select(i => (Math.Min(i, passed), i, i + 1))),
                    "Git-only simulations inflated the Go-verified count or lost the cumulative step number");
                Check(passed == 3 ? downgraded.Count == 0 : downgraded.Count == 1 && downgraded[0].Verified == passed,
                    "The immediate downgrade reported the wrong Go-verified prefix");
            }
        });
        await test("merge order enforces pinned ancestors and cancellation despite model preference", async () =>
        {
            var git = new TrialGit((tip, head) => new(tip + head, "merged"), (before, after) => before == "A" && after == "B");
            MergeOrderCandidate[] candidates = [new("p1", "a", "A", "root", "squash", true), new("p2", "b", "B", "root", "squash", true)];
            var rows = new Dictionary<string, MergeOrderRow>();
            using var timeout = new CancellationTokenSource();
            try
            {
                await MergeOrderService.PlanAndTrialAsync("root", candidates, rows, git,
                    new TrialValidator(commit =>
                    {
                        if (commit == "root") return new("passed", "baseline passed");
                        Check(commit == "rootA", "Descendant tried first");
                        timeout.Cancel();
                        return new("passed", "fixture pass");
                    }), (_, _, _) => Task.FromResult("""{"order":["p2","p1"]}"""), (_, _, _) => { }, _ => { }, timeout.Token);
                throw new InvalidOperationException("Cancelled analysis returned an order");
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                Check(!rows.ContainsKey("b"), "Cancelled trial advanced beyond the verified prefix");
            }
        });
        await test("merge order stops after unconfirmed validator cleanup even with an earlier passing prefix", async () =>
        {
            const string name = "adoprview-merge-order-fixture";
            var calls = new List<string>();
            var git = new TrialGit((tip, head) =>
            {
                calls.Add(head);
                return new(tip + head, "merged");
            });
            var validator = new TrialValidator(commit =>
            {
                if (commit is "root" or "rootA") return new("passed", "fixture pass");
                throw new MergeOrderCleanupException(name);
            });
            MergeOrderCandidate[] candidates = [new("p1", "a", "A", "root", "squash", true),
                new("p2", "b", "B", "root", "squash", true), new("p3", "c", "C", "root", "squash", true)];
            try
            {
                await MergeOrderService.PlanAndTrialAsync("root", candidates, new(), git, validator,
                    (_, _, _) => Task.FromResult("""{"order":["p1","p2","p3"]}"""), (_, _, _) => { }, _ => { }, CancellationToken.None);
                throw new InvalidOperationException("Analysis returned an order after cleanup timed out.");
            }
            catch (MergeOrderCleanupException ex)
            {
                Check(ex.Message.Contains(name) && calls.SequenceEqual(["A", "B", "C", "B"]),
                    "Cleanup failure did not identify the retained workspace or stop further trials.");
            }
        });
        await test("merge order cleanup removes read-only nested directories and files", async () =>
        {
            var root = Directory.CreateTempSubdirectory("adoprview-merge-order-readonly-").FullName;
            try
            {
                var cached = Directory.CreateDirectory(Path.Combine(root, "module-cache", "synthetic.example", "dep@v0.0.0")).FullName;
                var empty = Directory.CreateDirectory(Path.Combine(cached, "empty")).FullName;
                var file = Path.Combine(cached, "go.mod");
                File.WriteAllText(file, "module synthetic.example/dep\n");
                foreach (var path in new[] { file, empty, cached, Path.GetDirectoryName(cached)! })
                    File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);
                await MergeOrderGit.DeleteOwnedDirectoryAsync(root);
                Check(!Directory.Exists(root), "Read-only module-cache entries prevented confirmed cleanup");
            }
            finally
            {
                if (Directory.Exists(root))
                {
                    foreach (var entry in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories))
                        File.SetAttributes(entry, File.GetAttributes(entry) & ~FileAttributes.ReadOnly);
                    Directory.Delete(root, recursive: true);
                }
            }
        });
        await test("merge order simulates cumulative Git parents and conflicts without changing the fixture checkout", RealGitAsync);
        await test("merge order excludes only unrelated submodules and leaves pin changes unranked", SubmodulesAsync);
        await test("merge order timeout reports host, configured minutes and current module without raw diagnostics", () =>
        {
            const string stage = "vetting module 3 of 7";
            var validator = new MergeOrderLocal(new("unused"), "unused", ("wsl", "Fixture"), timeoutMinutes: 23);
            var timeout = validator.Failure(new(MergeOrderGo.TimedOut, [], "raw diagnostic", false), stage);
            Check(timeout.Status == "notChecked" && timeout.Detail.Contains("23 min on WSL (Fixture)") &&
                timeout.Detail.Contains(stage) && timeout.Detail.Contains("Settings > Analyze merge order") &&
                !timeout.Detail.Contains("raw diagnostic"), "Timeout did not identify the stalled step safely");
            var failure = validator.Failure(new(1, [], "fixture.go:3:1: undefined: missing", false), stage);
            Check(failure.Status == "checkFailed" && failure.Detail.Contains(stage) && !failure.Detail.Contains("fixture.go"),
                "A real Go rejection was hidden or its raw diagnostics escaped");
            return Task.CompletedTask;
        });
        await test("merge order distinguishes Windows tool launch failures from Go diagnostics", () =>
        {
            var validator = new MergeOrderLocal(new("unused"), "unused", ("windows-native", null));
            MergeOrderCheck Classify(string error) => validator.Failure(new(1, [], error, false), "vetting module 1 of 4");
            const string launcher = @"example.invalid/probe: C:\Fixture Go\pkg\tool\windows_amd64\vet.exe: fork/exec C:\Fixture Go\pkg\tool\windows_amd64\vet.exe: The directory name is invalid.";
            var launch = Classify(launcher);
            Check(launch.Status == "unavailable" && launch.Detail.Contains("Windows") && launch.Detail.Contains("module 1 of 4") &&
                !launch.Detail.Contains("Fixture Go"), "Windows launch failure was mistaken for a Go rejection or leaked a path");
            const string cacheMiss = "imports.go:5:2: example.invalid/dep@v1.0.0: reading file:///fixture/mod.zip: The system cannot find the file specified.";
            var cache = Classify("go: downloading example.invalid/dep v1.0.0\r\n" + cacheMiss);
            Check(cache.Status == "unavailable" && cache.Detail.Contains("offline Go cache") && !cache.Detail.Contains("fixture"),
                "Missing offline dependencies must allow Git-only fallback");
            Check(Classify("fixture.go:3:1: The directory name is invalid.").Status == "checkFailed" &&
                Classify("fork/exec C:\\fixture.exe: another failure\nfixture.go:3:1: The directory name is invalid.").Status == "checkFailed",
                "A source diagnostic incorrectly enabled Git-only fallback");
            foreach (var prerequisite in new[] { launcher, cacheMiss, "imports.go:5:2: module lookup disabled by GOPROXY=off" })
            foreach (var rejection in new[] { "bad.go:3:9: undefined: missing", "vet: bad.go:4:3: unreachable code", "import cycle not allowed" })
            foreach (var mixed in new[] { $"{prerequisite}\r\n# example.invalid/bad\r\n{rejection}", $"{rejection}\n{prerequisite}" })
            {
                var result = Classify(mixed);
                Check(result.Status == "checkFailed" && !result.Detail.Contains("bad.go") && !result.Detail.Contains("example.invalid"),
                    "A prerequisite masked an independent Go rejection or leaked its diagnostic");
            }
            return Task.CompletedTask;
        });
        await test("merge order selects only the configured Go host and reports missing native tools", async () =>
        {
            var root = Directory.CreateTempSubdirectory("adoprview-merge-order-host-").FullName;
            try
            {
                var settings = new AppSettings { WslDistro = "Fixture Distro" };
                Check(settings.FixHost() == ("windows-native", null), "Windows borrowed WSL host configuration");
                var missing = new MergeOrderLocal(new(root), root, settings.FixHost(), root);
                var check = await missing.PrepareAsync(default);
                Check(check.Status == "unavailable" && check.Detail.Contains("Windows"), "Missing selected-host Go was not reported");
                var bin = Directory.CreateDirectory(Path.Combine(root, "fixture bin")).FullName;
                File.WriteAllText(Path.Combine(bin, "go.exe"), "not an executable: selection fixture");
                var executable = MergeOrderGo.FindWindowsGo(string.Join(Path.PathSeparator, ["relative", root, $"\"{bin}\""]));
                Check(executable == Path.Combine(bin, "go.exe"), "Go lookup did not pick the explicit PATH executable");
                var command = MergeOrderGo.WindowsCommand(executable!, root, ["-C", "src/a b", "vet", "./..."]);
                Check(command.FileName == executable && command.ArgumentList.SequenceEqual(["-C", "src/a b", "vet", "./..."]) &&
                    command.Environment["GOTOOLCHAIN"] == "local" && command.Environment["GOFLAGS"] == "" &&
                    !command.Environment.ContainsKey("CGO_ENABLED") &&
                    !command.Environment.ContainsKey("GIT_CONFIG_VALUE_0"), "Unexpected native Go invocation or inherited auth");
                settings.FixBackend = "wsl";
                var wsl = MergeOrderGo.WslCommand(settings.FixHost().Distro!, root, Guid.NewGuid().ToString("N"), ["version"], 847);
                Check(wsl.ArgumentList.Take(6).SequenceEqual(["--distribution", "Fixture Distro", "--cd", root, "--exec", "/bin/sh"]) &&
                    wsl.ArgumentList[^2] == "847" && wsl.ArgumentList[^3].Contains("timeout --foreground \"$seconds\"") &&
                    !wsl.Environment.ContainsKey("WSLENV"), "Unexpected WSL distro, path, watchdog or environment");
                settings.WslDistro = "";
                Reject<ArgumentException>(() => settings.FixHost());
            }
            finally { MergeOrderGit.DeleteOwnedDirectory(root); }
        });
        if (Environment.GetEnvironmentVariable("ADOPRVIEW_MERGE_ORDER_REAL_GO") is { } backend)
        {
            await test("merge order detects cgo in test-only dependencies but not ordinary standard-library tests",
                () => TestOnlyCgoAsync(backend));
            if (backend == "windows-native")
                await test("merge order preserves Go-passed prefixes and known failures through real offline fallback with cgo disabled",
                    CumulativeImportCycleAsync);
            if (backend != "windows-native")
            {
                await test("merge order WSL cancellation reaps a descendant even in a separate process group", () => WslCancellationAsync(backend));
                await test("merge order WSL watchdog reaps a descendant without Windows cancellation", () => WslCancellationAsync(backend, watchdog: true));
            }
        }
    }

    static async Task CumulativeImportCycleAsync()
    {
        var root = Directory.CreateTempSubdirectory("adoprview-merge-order-cycle-").FullName;
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = limit.Token;
        try
        {
            var fixture = Directory.CreateDirectory(Path.Combine(root, "fixture")).FullName;
            var source = new MergeOrderGit(fixture);
            async Task<string> Git(params string[] args)
            {
                var result = await source.RunAsync(args, ct);
                Check(result.ExitCode == 0, string.Join(" ", args) + ": " + result.Error);
                return result.Text;
            }
            void Write(string path, string content)
            {
                var full = Path.Combine(fixture, path);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, content);
            }
            async Task<string> Commit(string name)
            {
                await Git("add", ".");
                await Git("commit", "-m", name);
                return await Git("rev-parse", "HEAD");
            }
            await Git("init", "--template=", "--initial-branch=main", "--object-format=sha1");
            Write("go.mod", "module synthetic.example/cycle\n\ngo 1.20\n");
            Write(@"a\a.go", "package a\n\nconst Value = 1\n");
            Write(@"b\b.go", "package b\n\nconst Value = 2\n");
            var baseline = await Commit("baseline");
            Write(@"a\a.go", "package a\n\nimport \"synthetic.example/cycle/b\"\n\nconst Value = b.Value\n");
            var first = await Commit("a imports b");
            await Git("checkout", "-b", "second", baseline);
            Write(@"b\b.go", "package b\n\nimport \"synthetic.example/cycle/a\"\n\nconst Value = a.Value\n");
            var second = await Commit("b imports a");
            await Git("checkout", "-b", "third", baseline);
            Write("independent.go", "package fixture\n\nconst Independent = 3\n");
            var third = await Commit("independent candidate");
            Write("go.mod", "module synthetic.example/cycle\n\ngo 1.20\n\nrequire synthetic.invalid/uncached v0.0.0\n");
            Write("missing.go", "package fixture\n\nimport _ \"synthetic.invalid/uncached\"\n");
            var missing = await Commit("uncached dependency");
            await Git("checkout", "-b", "cycle", first);
            Write(@"b\b.go", "package b\n\nimport \"synthetic.example/cycle/a\"\n\nconst Value = a.Value\n");
            var cycle = await Commit("cumulative import cycle");
            Write(@"nested\go.mod", "module synthetic.example/nested\n\ngo 1.20\n\nrequire synthetic.invalid/uncached v0.0.0\n");
            Write(@"nested\missing.go", "package nested\n\nimport _ \"synthetic.invalid/uncached\"\n");
            var cycleWithMissing = await Commit("cycle followed by unavailable module");

            var isolated = Directory.CreateDirectory(Path.Combine(root, "isolated")).FullName;
            var git = new MergeOrderGit(isolated);
            await git.InitAsync(ct);
            var objects = Path.Combine(fixture, ".git", "objects");
            foreach (var file in Directory.EnumerateFiles(objects, "*", SearchOption.AllDirectories))
            {
                var destination = Path.Combine(isolated, "objects", Path.GetRelativePath(objects, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination);
            }
            var goPath = Path.GetDirectoryName(MergeOrderGo.FindWindowsGo(Environment.GetEnvironmentVariable("PATH"))
                ?? throw new InvalidOperationException("The real-Go test requires installed native Go."))!;
            var work = Path.Combine(root, "validator");
            var validator = new MergeOrderLocal(git, work, ("windows-native", null), goPath);
            var ready = await validator.PrepareAsync(ct);
            Check(ready.Status == "passed", ready.Detail);
            var go = new MergeOrderGo(("windows-native", null), goPath);
            var cgoDefault = await go.RunAsync(work, ["env", "CGO_ENABLED"], ct);
            Check(cgoDefault.ExitCode == 0 && cgoDefault.Text == "0",
                "The import-cycle regression requires cgo disabled on the compiler-free native PATH.");
            foreach (var commit in new[] { baseline, first, second, third })
            {
                var check = await validator.CheckAsync(commit, ct);
                Check(check.Status == "passed", $"An independent candidate failed: {check.Status}: {check.Detail}");
            }
            var probeDir = Path.Combine(work, "probe");
            await git.ExportTreeAsync(cycle, probeDir, ct);
            var probe = await go.ListCgoPackagesAsync(work, "probe", ct, 60);
            Check(probe.ExitCode == 1 && probe.Error.Contains("import cycle not allowed", StringComparison.Ordinal),
                "The real offline cgo probe did not reproduce an import cycle: " + probe.Error);
            var rejected = await validator.CheckAsync(cycle, ct);
            Check(rejected.Status == "checkFailed", $"An import cycle was misclassified: {rejected.Status}: {rejected.Detail}");
            var missingCheck = await validator.CheckAsync(missing, ct);
            Check(missingCheck.Status == "unavailable", $"Uncached dependencies were not unavailable: {missingCheck.Status}: {missingCheck.Detail}");
            var cycleWithMissingCheck = await validator.CheckAsync(cycleWithMissing, ct);
            Check(cycleWithMissingCheck.Status == "checkFailed" && cycleWithMissingCheck.Detail.Contains("module 1 of 2 (go.mod)"),
                $"A later module hid a known Go failure: {cycleWithMissingCheck.Status}: {cycleWithMissingCheck.Detail}");

            MergeOrderCandidate[] candidates = [
                new("p1", "first", first, baseline, "squash", true),
                new("p2", "second", second, baseline, "squash", true),
                new("p3", "third", third, baseline, "squash", true),
                new("p4", "missing", missing, baseline, "squash", true),
            ];
            var rows = new Dictionary<string, MergeOrderRow>();
            var plan = await MergeOrderService.PlanAndTrialAsync(baseline, candidates, rows, git, validator,
                (_, _, _) => Task.FromResult("""{"order":["p1","p2","p3","p4"]}"""), (_, _, _) => { }, _ => { }, ct);
            Check(plan.GitOnlyReason is not null && plan.Order.SequenceEqual(["first", "third", "missing"]) &&
                rows["second"].Status == "checkFailed" && rows["first"].Status == "passed" &&
                rows["third"].Status == "passed" && rows["missing"].Status == "gitOnly",
                "A real offline dependency failure lost the Go-passed prefix, hid a known failure, or claimed Go validation.");
        }
        finally { await MergeOrderGit.DeleteOwnedDirectoryAsync(root); }
    }

    static async Task TestOnlyCgoAsync(string backend)
    {
        var root = Directory.CreateTempSubdirectory("adoprview-merge-order-test-cgo-").FullName;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var ct = limit.Token;
        var host = backend == "windows-native" ? (backend, (string?)null) : ("wsl", backend);
        var fixture = Directory.CreateDirectory(Path.Combine(root, "fixture")).FullName;
        var work = Path.Combine(root, "validator");
        var git = new MergeOrderGit(fixture);
        try
        {
            async Task<string> Git(params string[] args)
            {
                var result = await git.RunAsync(args, ct);
                Check(result.ExitCode == 0, string.Join(" ", args) + ": " + result.Error);
                return result.Text;
            }
            async Task<string> Commit(string name)
            {
                await Git("add", ".");
                await Git("commit", "-m", name);
                return await Git("rev-parse", "HEAD");
            }
            await Git("init", "--template=", "--initial-branch=main", "--object-format=sha1");
            File.WriteAllText(Path.Combine(fixture, "go.mod"), """
                module synthetic.example/test-only

                go 1.20

                require synthetic.example/helper v0.0.0
                replace synthetic.example/helper => ./testdata/helper
                """);
            File.WriteAllText(Path.Combine(fixture, "fixture.go"), "package fixture\n");
            var helper = Directory.CreateDirectory(Path.Combine(fixture, "testdata", "helper")).FullName;
            File.WriteAllText(Path.Combine(helper, "go.mod"), "module synthetic.example/helper\n\ngo 1.20\n");
            File.WriteAllText(Path.Combine(helper, "native.go"), "package helper\n\nimport \"C\"\n\nfunc Value() int { return int(C.int(7)) }\n");
            File.WriteAllText(Path.Combine(helper, "fallback.go"), "//go:build !cgo\n\npackage helper\n\nfunc Value() int { return 7 }\n");
            var test = Path.Combine(fixture, "fixture_test.go");
            File.WriteAllText(test, "package fixture_test\n\nimport (\"net\"; \"testing\")\n\nfunc TestNet(t *testing.T) { if net.IPv4len != 4 { t.Fatal(\"IPv4\") } }\n");
            var standard = await Commit("standard-library test dependencies");
            File.WriteAllText(test,
                "package fixture_test\n\nimport (\"testing\"; \"synthetic.example/helper\")\n\nfunc TestValue(t *testing.T) { if helper.Value() != 7 { t.Fatal(\"value\") } }\n");
            var testOnly = await Commit("test-only cgo dependency");
            var validator = new MergeOrderLocal(git, work, host);
            var ready = await validator.PrepareAsync(ct);
            Check(ready.Status == "passed", ready.Detail);
            var go = new MergeOrderGo(host);
            async Task<MergeOrderCommand> Probe(string commit, string dir)
            {
                var modules = await git.ExportTreeAsync(commit, Path.Combine(work, dir), ct);
                Check(modules.Modules.SequenceEqual(["go.mod"]), "The helper must only be analyzed as a dependency");
                var result = await go.ListCgoPackagesAsync(work, dir, ct, 60);
                Check(result.ExitCode == 0 && !result.Overflow, "Could not probe the fixture: " + result.Error);
                return result;
            }
            Check((await Probe(standard, "standard")).Text == "", "Standard-library test dependencies triggered cgo validation");
            var cgoDefault = await go.RunAsync(work, ["env", "CGO_ENABLED"], ct);
            Check(cgoDefault.ExitCode == 0 && cgoDefault.Text is "0" or "1", "Could not read the Go cgo default: " + cgoDefault.Error);
            if (cgoDefault.Text == "0")
            {
                var result = await validator.CheckAsync(testOnly, ct);
                Check(result.Status == "unavailable" && result.Detail.Contains("C compiler", StringComparison.Ordinal),
                    $"A test-only cgo dependency earned a rank with cgo disabled: {result.Status}: {result.Detail}");
            }
            Check((await Probe(testOnly, "with-test-dependency")).Text.Contains("cgo", StringComparison.Ordinal),
                "The probe missed the test-only dependency with cgo and a !cgo fallback");
        }
        finally { await MergeOrderGit.DeleteOwnedDirectoryAsync(root); }
    }

    static async Task WslCancellationAsync(string distro, bool watchdog = false)
    {
        var root = Directory.CreateTempSubdirectory("adoprview-merge-order-stop-").FullName;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var receipt = Guid.NewGuid().ToString("N");
        var command = MergeOrderGo.WslCommand(distro, root, receipt, ["-c", """
            /usr/bin/setsid /bin/sh -c '
                # /proc is mounted from the distro, so read reports the PID as seen from outside our namespace.
                IFS=" " read -r outside rest < /proc/self/stat
                printf "%s\n" "$outside" > pending
                /usr/bin/mv pending descendant
                exec /usr/bin/sleep 60
            ' &
            wait
            """.Replace("\r\n", "\n")], watchdog ? 2 : 60);
        var script = command.ArgumentList.IndexOf("-c") + 1;
        command.ArgumentList[script] = command.ArgumentList[script]
            .Replace("go=$(PATH=\"$path\" command -v go) || finish 127", "go=/bin/sh", StringComparison.Ordinal);
        var running = MergeOrderGo.RunWslAsync(command, root, receipt, limit.Token);
        try
        {
            var marker = Path.Combine(root, "descendant");
            while (!File.Exists(marker) && !running.IsCompleted) await Task.Delay(25, limit.Token);
            if (!File.Exists(marker))
            {
                var result = await running;
                throw new InvalidOperationException($"The WSL fixture exited before starting a Linux descendant ({result.ExitCode}): {result.Error}");
            }
            if (watchdog)
                Check((await running).ExitCode == MergeOrderGo.TimedOut, "The Linux watchdog did not report a timeout");
            else
            {
                limit.Cancel();
                await ExpectCancelled();
            }
            Check(File.Exists(Path.Combine(root, receipt + ".done")), "Missing Linux cleanup receipt");
            var pid = int.Parse(File.ReadAllText(marker));
            var probe = new ProcessStartInfo(WslCopilotRunTransport.WslExecutable) { WorkingDirectory = Environment.SystemDirectory };
            foreach (var arg in new[] { "--distribution", distro, "--exec", "/usr/bin/test", "!", "-e", $"/proc/{pid}/stat" })
                probe.ArgumentList.Add(arg);
            using var probeLimit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var stopped = await MergeOrderProcess.RunAsync(probe, probeLimit.Token);
            Check(stopped.ExitCode == 0, "The cancelled WSL validator left its Linux descendant alive");
        }
        finally
        {
            if (!running.IsCompleted)
            {
                limit.Cancel();
                await ExpectCancelled();
            }
            if (File.Exists(Path.Combine(root, receipt + ".done"))) await MergeOrderGit.DeleteOwnedDirectoryAsync(root);
        }

        async Task ExpectCancelled()
        {
            try { await running; }
            catch (OperationCanceledException) when (limit.IsCancellationRequested) { return; }
            throw new InvalidOperationException("The WSL fixture did not acknowledge cancellation.");
        }
    }

    sealed class TrialGit(Func<string, string, MergeOrderTrial> merge, Func<string, string, bool>? ancestor = null,
        Func<CancellationToken, Task<HashSet<string>>>? paths = null) : IMergeOrderGit
    {
        public Task<bool> IsAncestorAsync(string before, string after, CancellationToken ct) => Task.FromResult(ancestor?.Invoke(before, after) ?? false);
        public Task<HashSet<string>> ChangedPathsAsync(string common, string head, CancellationToken ct) =>
            paths?.Invoke(ct) ?? Task.FromResult(new HashSet<string>());
        public Task<MergeOrderTrial> MergeAsync(string tip, string head, string strategy, CancellationToken ct) => Task.FromResult(merge(tip, head));
    }

    sealed class TrialValidator(Func<string, MergeOrderCheck> check, MergeOrderCheck? ready = null) : IMergeOrderValidator
    {
        public Task<MergeOrderCheck> PrepareAsync(CancellationToken ct) => Task.FromResult(ready ?? new("passed", ""));
        public Task<MergeOrderCheck> CheckAsync(string commit, CancellationToken ct) => Task.FromResult(check(commit));
    }

    static async Task SubmodulesAsync()
    {
        var root = Directory.CreateTempSubdirectory("adoprview-merge-order-submodules-").FullName;
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = limit.Token;
        try
        {
            var fixture = Directory.CreateDirectory(Path.Combine(root, "fixture")).FullName;
            var source = new MergeOrderGit(fixture);
            async Task<string> Git(params string[] args)
            {
                var result = await source.RunAsync(args, ct);
                Check(result.ExitCode == 0, string.Join(" ", args) + ": " + result.Error);
                return result.Text;
            }
            void Write(string path, string content)
            {
                var full = Path.Combine(fixture, path);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, content);
            }
            async Task<string> CommitIndex(string name) =>
                await Git("commit-tree", await Git("write-tree"), "-p", await Git("rev-parse", "HEAD"), "-m", name);
            var pin = new string('1', 40);
            var nextPin = new string('2', 40);
            await Git("init", "--template=", "--initial-branch=main", "--object-format=sha1");
            Write(@"app\go.mod", "module synthetic.example/app\n\ngo 1.20\n");
            Write(@"app\app.go", "package app\n\nconst Value = 1\n");
            Write(".gitmodules", "[submodule \"external\"]\n\tpath = external\n\turl = https://synthetic.invalid/never-fetch\n");
            await Git("add", ".");
            await Git("update-index", "--add", "--cacheinfo", $"160000,{pin},external");
            await Git("commit", "-m", "baseline with unrelated missing submodule object");
            var baseline = await Git("rev-parse", "HEAD");
            await Git("update-index", "--cacheinfo", $"160000,{nextPin},external");
            var changedPin = await CommitIndex("changed submodule pin");
            await Git("read-tree", baseline);
            await Git("update-index", "--force-remove", "external");
            var removedPin = await CommitIndex("removed submodule");
            var blob = await Git("rev-parse", $"{baseline}:app/app.go");
            await Git("update-index", "--add", "--cacheinfo", $"100644,{blob},external");
            var replacedPin = await CommitIndex("submodule replaced by regular file");
            await Git("read-tree", baseline);
            await Git("update-index", "--add", "--cacheinfo", $"160000,{pin},additional");
            var addedPin = await CommitIndex("added submodule");
            await Git("read-tree", baseline);
            await Git("update-index", "--add", "--cacheinfo", $"160000,{pin},app/dependency");
            var insideModule = await CommitIndex("submodule inside module");
            await Git("read-tree", baseline);
            var modBlob = await Git("rev-parse", $"{baseline}:app/go.mod");
            await Git("update-index", "--add", "--cacheinfo", $"100644,{modBlob},go.mod");
            var rootModule = await CommitIndex("root module contains submodule");
            await Git("read-tree", baseline);
            Write(@"app\go.mod", "module synthetic.example/app\n\ngo 1.20\n\nrequire synthetic.example/external v0.0.0\nreplace synthetic.example/external => ../external\n");
            await Git("add", "app/go.mod");
            var replacement = await CommitIndex("replacement into excluded submodule");
            await Git("read-tree", baseline);
            Write(@"app\go.mod", "module synthetic.example/app\n\ngo 1.20\n");
            Write(@"app\first.go", "package app\n\nconst First = 2\n");
            await Git("add", "app/first.go");
            var first = await CommitIndex("independent first");
            await Git("read-tree", baseline);
            Write(@"app\second.go", "package app\n\nconst Second = 3\n");
            await Git("add", "app/second.go");
            var second = await CommitIndex("independent second");
            var status = await Git("status", "--short");

            var isolated = Directory.CreateDirectory(Path.Combine(root, "isolated")).FullName;
            var git = new MergeOrderGit(isolated);
            await git.InitAsync(ct);
            var objects = Path.Combine(fixture, ".git", "objects");
            foreach (var file in Directory.EnumerateFiles(objects, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(isolated, "objects", Path.GetRelativePath(objects, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target);
            }
            foreach (var commit in new[] { baseline, changedPin })
            {
                var destination = Path.Combine(root, commit);
                var tree = await git.ExportTreeAsync(commit, destination, ct);
                Check(tree.Modules.SequenceEqual(["app/go.mod"]) && tree.ExcludedSubmodules == 1, "Wrong module/submodule scope");
                Check(!Path.Exists(Path.Combine(destination, "external")) &&
                    (await git.RunAsync(["cat-file", "-e", commit == baseline ? pin : nextPin], ct)).ExitCode != 0,
                    "Excluded submodule was materialized or fetched");
            }
            var validatorRoot = Path.Combine(root, "validator");
            var unavailable = new MergeOrderLocal(git, validatorRoot, ("windows-native", null), root);
            foreach (var commit in new[] { insideModule, rootModule })
            {
                var check = await unavailable.CheckAsync(commit, ct);
                Check(check.Status == "unavailable" && check.Detail.Contains("inside a tracked Go module"), check.Detail);
            }
            foreach (var commit in new[] { changedPin, removedPin, replacedPin, addedPin })
            foreach (var strategy in new[] { "squash", "noFastForward" })
            {
                var merge = await git.MergeAsync(baseline, commit, strategy, ct);
                Check(merge.Commit is null && merge.Status == "unverified" && merge.Detail?.Contains("submodule pin") == true,
                    "A submodule pin change was not explicitly excluded");
            }
            var fromOlderTarget = await git.MergeAsync(changedPin, first, "squash", ct);
            Check(fromOlderTarget.Commit is not null, "An unrelated PR based on an older target was excluded");
            var retainedPin = await git.RunAsync(["rev-parse", fromOlderTarget.Commit! + ":external"], ct);
            Check(retainedPin.Text == nextPin, "The unrelated merge changed the target's newer pin");
            var rows = new Dictionary<string, MergeOrderRow>();
            MergeOrderCandidate[] candidates = [
                new("p1", "pin", changedPin, baseline, "squash", false),
                new("p2", "first", first, baseline, "squash", false),
                new("p3", "second", second, baseline, "noFastForward", false),
            ];
            async Task Plan(IMergeOrderValidator validator, string? fallback = null)
            {
                rows.Clear();
                var result = await MergeOrderService.PlanAndTrialAsync(baseline, candidates, rows, git, validator,
                    (ids, hints, _) =>
                    {
                        Check(ids.SequenceEqual(["p1", "p2", "p3"]) && hints.Count() == 3,
                            "Unexpected model metadata; only opaque IDs and structural hints belong here");
                        return Task.FromResult("""{"order":["p1","p2","p3"]}""");
                    }, (_, _, _) => { }, _ => { }, ct);
                Check(result.Order.SequenceEqual(["first", "second"]) && result.GitOnlyReason == fallback &&
                    rows["pin"].Status == "unverified" && rows["pin"].Detail.Contains("submodule pin"),
                    "A pin change blocked unrelated candidates or earned a rank");
            }
            await Plan(new TrialValidator(_ => new("passed", "fixture pass")));
            await Plan(new TrialValidator(commit => commit == baseline ? new("notChecked", "baseline timeout")
                : throw new InvalidOperationException("Go was called in Git-only mode")), "Target baseline: baseline timeout");
            Check(rows["first"].Status == "gitOnly" && rows["second"].Status == "gitOnly", "Real Git fallback claimed Go validation");
            if (Environment.GetEnvironmentVariable("ADOPRVIEW_MERGE_ORDER_REAL_GO") is { } backend)
            {
                var host = backend == "windows-native" ? (backend, (string?)null) : ("wsl", backend);
                var real = new MergeOrderLocal(git, validatorRoot, host);
                var ready = await real.PrepareAsync(ct);
                Check(ready.Status == "passed", ready.Detail);
                var passed = await real.CheckAsync(baseline, ct);
                Check(passed.Status == "passed" && passed.Detail.Contains("Excluded 1 unrelated submodule") &&
                    !passed.Detail.Contains("external"), passed.Detail);
                await Plan(real);
                Check(rows["first"].Detail.Contains("Excluded 1 unrelated submodule") &&
                    rows["second"].Detail.Contains("Excluded 1 unrelated submodule"), "Passing steps hid excluded scope");
                var replaced = await real.CheckAsync(replacement, ct);
                Check(replaced.Status == "unavailable" && replaced.Detail.Contains("local replacement"), replaced.Detail);
            }
            foreach (var path in new[] { "../bad", "sub/COM1.txt", "sub/alias~1.txt", "sub/bad:stream", "sub/dot." })
                Reject<InvalidDataException>(() => MergeOrderGit.ParseTree(Encoding.UTF8.GetBytes($"160000 commit {pin}\t{path}\0")));
            foreach (var pair in new[] {
                $"160000 commit {pin}\tDir\0" + $"100644 blob {blob}\tdir/a\0",
                $"100644 blob {blob}\tdir/a\0" + $"160000 commit {pin}\tdir\0",
                $"160000 commit {pin}\tlink\0" + $"160000 commit {pin}\tLINK\0",
            })
                Reject<InvalidDataException>(() => MergeOrderGit.ParseTree(Encoding.UTF8.GetBytes(pair)));
            Reject<InvalidDataException>(() => MergeOrderGit.ParseTree(
                Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat($"160000 commit {pin}\tlink\0", 20_001)))));
            Check(await Git("rev-parse", "HEAD") == baseline && await Git("status", "--short") == status,
                "Analysis modified the fixture checkout, index or refs");
        }
        finally { await MergeOrderGit.DeleteOwnedDirectoryAsync(root); }
    }

    static async Task RealGitAsync()
    {
        var root = Directory.CreateTempSubdirectory("adoprview-merge-order-").FullName;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        try
        {
            var fixture = Directory.CreateDirectory(Path.Combine(root, "fixture")).FullName;
            var isolated = Directory.CreateDirectory(Path.Combine(root, "isolated")).FullName;
            var source = new MergeOrderGit(fixture);
            var git = new MergeOrderGit(isolated);
            async Task<string> Fixture(params string[] args)
            {
                var result = await source.RunAsync(args, ct);
                Check(result.ExitCode == 0, string.Join(" ", args) + ": " + result.Error);
                return result.Text;
            }
            void Write(string path, byte[] data)
            {
                path = Path.Combine(fixture, path);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, data);
            }
            async Task<string> Commit(string name)
            {
                await Fixture("add", ".");
                await Fixture("commit", "-m", name);
                return await Fixture("rev-parse", "HEAD");
            }
            await Fixture("init", "--template=", "--initial-branch=main", "--object-format=sha1");
            await Fixture("config", "core.autocrlf", "false");
            Write("shared.txt", "baseline\n"u8.ToArray());
            Write(".gitattributes", "raw.bin export-ignore\n"u8.ToArray());
            Write("raw.bin", [0, 13, 10, 255, 128]);
            foreach (var mod in new[] { "go.mod", @"vendor\dep\go.mod", @"testdata\fixture\go.mod" })
                Write(mod, "module synthetic.example/fixture\n\ngo 1.20\n"u8.ToArray());
            Write("fixture.go", "package fixture\n"u8.ToArray());
            var baseline = await Commit("baseline");
            await Fixture("checkout", "-b", "cgo", baseline);
            Write("native.go", "package fixture\n\n/*\nstatic int number(void) { return 7; }\n*/\nimport \"C\"\n\nfunc Native() int { return int(C.number()) }\n"u8.ToArray());
            var cgoCommit = await Commit("cgo peer");
            await Fixture("checkout", "-b", "first", baseline);
            Write("shared.txt", "first\n"u8.ToArray());
            var first = await Commit("first");
            await Fixture("checkout", "-b", "stacked", first);
            Write("stacked.txt", "stacked change\n"u8.ToArray());
            var stacked = await Commit("stacked");
            await Fixture("checkout", "-b", "same-tree-target", baseline);
            Write("shared.txt", "first\n"u8.ToArray());
            var sameTreeTarget = await Commit("same tree, different parent history from the candidate");
            await Fixture("checkout", "-b", "conflict", baseline);
            Write("shared.txt", "conflict\n"u8.ToArray());
            var conflicting = await Commit("conflicting");
            await Fixture("checkout", "-b", "independent", baseline);
            Write(@"nested\go.mod", "module synthetic.example/nested\n\ngo 1.26\n"u8.ToArray());
            var independent = await Commit("independent");
            var refs = await Fixture("show-ref");

            await git.InitAsync(ct);
            const string remote = "https://dev.azure.com/offline/project/_git/fixture";
            async Task<MergeOrderCommand> LocalFetch(ProcessStartInfo info, CancellationToken token)
            {
                var url = info.ArgumentList.IndexOf("--") + 1;
                Check(info.ArgumentList[url] == remote && info.Environment["GIT_ALLOW_PROTOCOL"] == "https", "Unexpected transport");
                info.ArgumentList[url] = fixture;
                info.Environment["GIT_ALLOW_PROTOCOL"] = "file";
                info.Environment["GIT_CONFIG_COUNT"] = "0";
                info.Environment["GIT_TRACE_PACKET"] = "1";
                var result = await MergeOrderProcess.RunAsync(info, token);
                if (info.ArgumentList.Last().StartsWith("+" + first, StringComparison.Ordinal))
                    Check(result.Error.Contains("have " + baseline), "Source fetch did not advertise the pinned target");
                return result;
            }
            string[] pins = [baseline, first, new string('f', 40), stacked, conflicting, independent, sameTreeTarget, cgoCommit];
            for (var i = 0; i < pins.Length; i++)
                Check(await git.FetchAsync(remote, "offline", pins[i], i, ct, LocalFetch) == (i != 2),
                    $"Unexpected fetch result for pin {i}");
            var tips = await Isolated("for-each-ref", "--format=%(objectname)", "refs/adoprview");
            Check(tips.Split('\n', StringSplitOptions.TrimEntries).ToHashSet().SetEquals(pins.Where((_, i) => i != 2)),
                "A failed or later fetch displaced earlier negotiation tips");
            var squash = await git.MergeAsync(baseline, first, "squash", ct);
            Check(squash.Commit is not null, "First merge failed: " + squash.Status);
            var squashParents = (await git.RunAsync(["rev-list", "-1", "--parents", squash.Commit!], ct)).Text.Split(' ');
            Check(squashParents.SequenceEqual([squash.Commit, baseline]), "Squash did not synthesize one parent");
            Check((await git.MergeAsync(squash.Commit!, conflicting, "noFastForward", ct)).Status == "conflict",
                "Did not find cumulative conflict");
            var next = await git.MergeAsync(squash.Commit!, independent, "noFastForward", ct);
            Check(next.Commit is not null, "Independent cumulative merge failed");
            var mergeParents = (await git.RunAsync(["rev-list", "-1", "--parents", next.Commit!], ct)).Text.Split(' ');
            Check(mergeParents.SequenceEqual([next.Commit, squash.Commit, independent]), "No-fast-forward did not preserve two parents");

            var noOp = await git.MergeAsync(sameTreeTarget, first, "squash", ct);
            Check(noOp is { Commit: null, Status: "alreadyIncluded" }, "Equal-tree squash should remain a no-op");
            MergeOrderCandidate[] stack =
                [new("p1", "first", first, baseline, "noFastForward", false), new("p2", "stacked", stacked, baseline, "noFastForward", false)];
            var validated = new List<string>();
            var plan = await MergeOrderService.PlanAndTrialAsync(sameTreeTarget, stack, [], git,
                new TrialValidator(commit => { validated.Add(commit); return new("passed", "fixture pass"); }),
                (_, _, _) => Task.FromResult("""{"order":["p2","p1"]}"""), (_, _, _) => { }, _ => { }, ct);
            Check(plan.Order.SequenceEqual(["first", "stacked"]) && validated.Count == 3 && validated[0] == sameTreeTarget,
                "Equal-tree no-fast-forward must earn validation before its stacked dependent can advance");
            validated.RemoveAt(0);
            var equalTreeParents = (await git.RunAsync(["rev-list", "-1", "--parents", validated[0]], ct)).Text.Split(' ');
            Check(equalTreeParents.SequenceEqual([validated[0], sameTreeTarget, first]), "Equal-tree merge did not record both histories");
            Check((await git.RunAsync(["diff", "--quiet", sameTreeTarget, validated[0]], ct)).ExitCode == 0,
                "An ancestry-only merge changed the target tree");
            var alreadyMerged = await git.MergeAsync(validated[0], first, "noFastForward", ct);
            Check(alreadyMerged is { Commit: null, Status: "alreadyIncluded" }, "An already-merged source should remain a no-op");

            async Task<string> Isolated(params string[] args)
            {
                var command = await git.RunAsync(args, ct);
                Check(command.ExitCode == 0, string.Join(" ", args) + ": " + command.Error);
                return command.Text;
            }
            var blob = await Isolated("rev-parse", $"{baseline}:shared.txt");
            await Isolated("read-tree", baseline);
            await Isolated("update-index", "--add", "--cacheinfo", $"120000,{blob},fixture-link");
            var unsupported = await Isolated("commit-tree", await Isolated("write-tree"), "-p", baseline, "-m", "Unsupported tracked link");
            var validatorRoot = Path.Combine(root, "validator");
            var validator = new MergeOrderLocal(git, validatorRoot, ("windows-native", null), root);
            var check = await validator.CheckAsync(unsupported, ct);
            Check(check.Status == "unavailable" && check.Detail.Contains("symlinks", StringComparison.Ordinal),
                "Unsupported tree did not report why validation was unavailable");

            var destination = Path.Combine(root, "tracked-tree");
            var modules = await git.ExportTreeAsync(next.Commit!, destination, ct);
            Check(modules.Modules.SequenceEqual(["go.mod", "nested/go.mod"]), "Tracked module inventory was incomplete or included fixtures");
            Check(File.ReadAllBytes(Path.Combine(destination, "raw.bin")).SequenceEqual(new byte[] { 0, 13, 10, 255, 128 }),
                "Materialization used attributes or converted blob bytes");
            Reject<InvalidDataException>(() => MergeOrderGit.ParseTree(Encoding.UTF8.GetBytes($"120000 blob {first}\tbad\0")));
            Reject<InvalidDataException>(() => MergeOrderGit.ParseTree(Encoding.UTF8.GetBytes($"160000 blob {first}\tbad\0")));
            foreach (var path in new[] { "../bad", "sub/COM1.txt", "sub/alias~1.txt", "sub/bad:stream", "sub/dot." })
                Reject<InvalidDataException>(() => MergeOrderGit.ParseTree(Encoding.UTF8.GetBytes($"100644 blob {first}\t{path}\0")));
            Reject<InvalidDataException>(() => MergeOrderGit.ParseTree(Encoding.UTF8.GetBytes($"100644 blob {first}\tDir/a\0" +
                $"100644 blob {first}\tdir/b\0")));
            Reject<InvalidDataException>(() => MergeOrderLocal.CheckReplacements(
                """{"Replace":[{"New":{"Path":"../fixture"}}]}"""u8.ToArray(), destination, destination));
            MergeOrderLocal.CheckReplacements("""{"Replace":[{"New":{"Path":"./nested"}}]}"""u8.ToArray(), destination, destination);
            if (Environment.GetEnvironmentVariable("ADOPRVIEW_MERGE_ORDER_REAL_GO") is { } backend)
            {
                var host = backend == "windows-native" ? (backend, (string?)null) : ("wsl", backend);
                var real = new MergeOrderLocal(git, validatorRoot, host);
                var ready = await real.PrepareAsync(ct);
                Check(ready.Status == "passed", ready.Detail);
                var passed = await real.CheckAsync(baseline, ct);
                Check(passed.Status == "passed", passed.Detail);
                var cgoState = await new MergeOrderGo(host).RunAsync(validatorRoot, ["env", "CGO_ENABLED"], ct);
                var cgo = await real.CheckAsync(cgoCommit, ct);
                Check(cgoState.Text == "1" ? cgo.Status == "passed" : cgoState.Text == "0" &&
                    cgo.Status == "unavailable" && cgo.Detail.Contains("C compiler", StringComparison.Ordinal),
                    $"Expected Go's native cgo default ({cgoState.Text}) to be honored: {cgo.Status}: {cgo.Detail}");
                Check(!Directory.EnumerateDirectories(validatorRoot).Any(dir => Guid.TryParseExact(Path.GetFileName(dir), "N", out _)),
                    "Successful tool run leaked its trial tree");
            }
            Check(await Fixture("show-ref") == refs && await Fixture("rev-parse", "HEAD") == independent &&
                (await Fixture("status", "--short")).Length == 0, "Analysis modified the fixture checkout or refs");
        }
        finally { MergeOrderGit.DeleteOwnedDirectory(root); }
    }
}
