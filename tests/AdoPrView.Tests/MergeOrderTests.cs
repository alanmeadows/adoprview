using System.Formats.Tar;
using System.IO;
using System.Reflection;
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
            string[] ids = ["p1", "p2"];
            Check(MergeOrderModel.ParseOrder("""{"order":["p2","p1"]}""", ids)?.SequenceEqual(["p2", "p1"]) == true, "Valid proposal rejected");
            foreach (var output in new[] { """{"order":["p1","p1"]}""", """{"order":["p1","p3"]}""",
                """{"order":["p1"]}""", """{"order":["p1",2]}""", """{"order":["p1","p2"],"extra":true}""", "not JSON" })
                Check(MergeOrderModel.ParseOrder(output, ids) is null, "Invalid proposal accepted: " + output);
            return Task.CompletedTask;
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
            var snapshot = new Snapshot { Prs = [Pr("1", repo, "main"), Pr("2", otherRepo, "main", org: "other"), Pr("3", repo, "other"),
                Pr("4", repo, "main", Lane.Waiting), Pr("5", repo, "main", draft: true), Pr("6", repo, "main")] };
            var request = new MergeOrderRequest(Guid.NewGuid(), "needsHuman", "all", "", "", ["1", "6"], "squash", "", true);
            var selection = PrService.SelectMergeOrder(snapshot, new(), request).Selection;
            Check(selection.Group.Repo == repo && selection.Group.Target == "refs/heads/main" &&
                selection.Members.Select(p => p.Key).SequenceEqual(["1", "6"]), "Wrong target group or membership");
            Check(PrService.SelectMergeOrder(snapshot, new(), request with { Repo = "fixture/sample/shared-name" }).Selection.Group == selection.Group,
                "The qualified repository filter rejected its own group");
            Reject<InvalidOperationException>(() => PrService.SelectMergeOrder(snapshot, new(), request with { Repo = "other/sample/shared-name" }));
            Reject<InvalidOperationException>(() => PrService.SelectMergeOrder(snapshot, new(), request with { Keys = ["1"] }));
            Reject<InvalidOperationException>(() => PrService.SelectMergeOrder(snapshot, new(), request with { Keys = ["1", "4", "6"] }));
            Reject<InvalidOperationException>(() => PrService.SelectMergeOrder(snapshot, new(), request with { Lane = "" }));
            snapshot.Prs[0].Lane = Lane.Waiting;
            Reject<InvalidOperationException>(() => PrService.SelectMergeOrder(snapshot, new(), request));

            var mapping = new RepoRef { Org = "fixture", Project = "Sample", Repo = "shared-name" };
            var url = PrService.CheckMergeOrderRemote(mapping, "https://fixture@dev.azure.com/fixture/Sample/_git/shared-name", selection.Group);
            Check(url == "https://dev.azure.com/fixture/Sample/_git/shared-name", "Did not strip ADO's username");
            Reject<InvalidDataException>(() => PrService.CheckMergeOrderRemote(mapping, "https://dev.azure.com/fixture/Sample/_git/someone-else", selection.Group));
            Reject<InvalidDataException>(() => PrService.CheckMergeOrderRemote(mapping, "https://dev.azure.com.example.test/fixture/Sample/_git/shared-name", selection.Group));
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
                (_, _, _) => Task.FromResult("""{"order":["p1","p1","p3"]}"""), (_, _) => { }, _ => { }, CancellationToken.None);
            Check(result.Planner == "fallback" && result.Order.SequenceEqual(["b", "a"]), "Wrong fallback prefix");
            Check(calls.SequenceEqual(["root/A", "root/B", "rootB/A", "rootBA/C"]) && rows["c"].Status == "conflict",
                "A failed compile wrongly advanced the tip or was not retried");
            rows.Clear();
            result = await MergeOrderService.PlanAndTrialAsync("root", candidates, rows, git,
                new TrialValidator(commit => commit == "rootB" ? new("passed", "fixture pass") : new("unavailable", "deps missing")),
                (_, _, _) => Task.FromResult("""{"order":["p2","p1","p3"]}"""), (_, _) => { }, _ => { }, CancellationToken.None);
            Check(result.Planner == "copilot" && result.ValidationUnavailable && result.Order.Length == 0 && rows["a"].Status == "unavailable",
                "An unavailable validator published ranks");
        });
        await test("merge order enforces pinned ancestors and cancellation despite model preference", async () =>
        {
            var git = new TrialGit((tip, head) => new(tip + head, "merged"), (before, after) => before == "A" && after == "B");
            MergeOrderCandidate[] candidates = [new("p1", "a", "A", "root", "squash", true), new("p2", "b", "B", "root", "squash", true)];
            var rows = new Dictionary<string, MergeOrderRow>();
            using var timeout = new CancellationTokenSource();
            var result = await MergeOrderService.PlanAndTrialAsync("root", candidates, rows, git,
                new TrialValidator(commit =>
                {
                    Check(commit == "rootA", "Descendant tried first");
                    timeout.Cancel();
                    return new("passed", "fixture pass");
                }), (_, _, _) => Task.FromResult("""{"order":["p2","p1"]}"""), (_, _) => { }, _ => { }, timeout.Token);
            Check(result.Order.SequenceEqual(["a"]) && rows["b"].Status == "notChecked", "Cancelled trial advanced beyond the verified prefix");
        });
        await test("merge order stops after unconfirmed validator cleanup even with an earlier passing prefix", async () =>
        {
            const string name = "adoprview-merge-order-fixture";
            using var deadline = new CancellationTokenSource();
            deadline.Cancel();
            var calls = new List<string>();
            var git = new TrialGit((tip, head) =>
            {
                calls.Add(head);
                return new(tip + head, "merged");
            });
            var validator = new TrialValidator(commit =>
            {
                if (commit == "rootA") return new("passed", "fixture pass");
                MergeOrderDocker.RemoveContainerAsync(name, created: true,
                    _ => Task.FromCanceled<MergeOrderCommand>(deadline.Token)).GetAwaiter().GetResult();
                throw new InvalidOperationException("Cleanup unexpectedly returned.");
            });
            MergeOrderCandidate[] candidates = [new("p1", "a", "A", "root", "squash", true),
                new("p2", "b", "B", "root", "squash", true), new("p3", "c", "C", "root", "squash", true)];
            try
            {
                await MergeOrderService.PlanAndTrialAsync("root", candidates, new(), git, validator,
                    (_, _, _) => Task.FromResult("""{"order":["p1","p2","p3"]}"""), (_, _) => { }, _ => { }, CancellationToken.None);
                throw new InvalidOperationException("Analysis returned an order after cleanup timed out.");
            }
            catch (InvalidOperationException ex) when (ex.InnerException is OperationCanceledException)
            {
                Check(ex.Message.Contains(name) && calls.SequenceEqual(["A", "B"]),
                    "Cleanup failure did not identify the container or stop further trials.");
            }
        });
        await test("merge order simulates cumulative Git parents and conflicts without changing the fixture checkout", RealGitAsync);
    }

    sealed class TrialGit(Func<string, string, MergeOrderTrial> merge, Func<string, string, bool>? ancestor = null) : IMergeOrderGit
    {
        public Task<bool> IsAncestorAsync(string before, string after, CancellationToken ct) => Task.FromResult(ancestor?.Invoke(before, after) ?? false);
        public Task<HashSet<string>> ChangedPathsAsync(string common, string head, CancellationToken ct) => Task.FromResult(new HashSet<string>());
        public Task<MergeOrderTrial> MergeAsync(string tip, string head, string strategy, CancellationToken ct) => Task.FromResult(merge(tip, head));
    }

    sealed class TrialValidator(Func<string, MergeOrderCheck> check) : IMergeOrderValidator
    {
        public Task<MergeOrderCheck> CheckAsync(string commit, CancellationToken ct) => Task.FromResult(check(commit));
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
                Write(mod, "module synthetic.example/fixture\n\ngo 1.26\n"u8.ToArray());
            var baseline = await Commit("baseline");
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
            var objects = Path.Combine(fixture, ".git", "objects");
            foreach (var file in Directory.EnumerateFiles(objects, "*", SearchOption.AllDirectories))
            {
                var dest = Path.Combine(isolated, "objects", Path.GetRelativePath(objects, file));
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(file, dest);
            }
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
                (_, _, _) => Task.FromResult("""{"order":["p2","p1"]}"""), (_, _) => { }, _ => { }, ct);
            Check(plan.Order.SequenceEqual(["first", "stacked"]) && validated.Count == 2,
                "Equal-tree no-fast-forward must earn validation before its stacked dependent can advance");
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
            var validator = new MergeOrderDocker(git, isolated, "sha256:" + new string('a', 64));
            // Skip the Docker preflight: this tree must be rejected before a container is created.
            typeof(MergeOrderDocker).GetField("_ready", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(validator, true);
            var check = await validator.CheckAsync(unsupported, ct);
            Check(check.Status == "unavailable" && check.Detail.Contains("symlinks", StringComparison.Ordinal),
                "Unsupported tree did not report why validation was unavailable");

            using var tar = new MemoryStream();
            var modules = await git.ExportTreeAsync(next.Commit!, tar, ct);
            Check(modules.SequenceEqual(["go.mod", "nested/go.mod"]), "Tracked module inventory was incomplete or included fixtures");
            tar.Position = 0;
            using var archive = new TarReader(tar);
            TarEntry? entry;
            byte[]? bytes = null;
            while ((entry = archive.GetNextEntry()) is not null)
                if (entry.Name == "raw.bin")
                {
                    using var data = new MemoryStream();
                    entry.DataStream!.CopyTo(data);
                    bytes = data.ToArray();
                }
            Check(bytes?.SequenceEqual(new byte[] { 0, 13, 10, 255, 128 }) == true, "Archive used attributes or converted blob bytes");
            Reject<InvalidDataException>(() => MergeOrderGit.ParseTree(Encoding.UTF8.GetBytes($"120000 blob {first}\tbad\0")));
            Check(await Fixture("show-ref") == refs && await Fixture("rev-parse", "HEAD") == independent &&
                (await Fixture("status", "--short")).Length == 0, "Analysis modified the fixture checkout or refs");
        }
        finally { MergeOrderGit.DeleteOwnedDirectory(root); }
    }
}
