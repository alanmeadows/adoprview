using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AdoPrView;

static class MergeChecksTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    public static async Task Run(Func<string, Func<Task>, Task> test)
    {
        await test("dashboard local merge checks batch real Git, reuse exact pairs and defer to ADO", LocalMergeAsync);
        await test("dashboard local merge follows stacked branch reads during an in-flight batch and excludes fork sources", LocalStackAsync);
        await test("dashboard local merge drops obsolete work, reports fetch errors and cancels on exit", LocalMergeLifetimeAsync);
        await test("ignored drafts skip attention, detailed reads and merge writes while non-drafts retain classification", async () =>
        {
            using var f = new Fixture();
            f.Store.Current.IgnoreDrafts = true;
            var draft = f.Add(); draft.Draft = true; draft.MergeStatus = "conflicts";
            var normal = f.Add(id: 2); normal.MergeStatus = "conflicts";
            f.FailPrs.Add(draft.Key);
            await f.Service.RefreshAsync(forceMergeCheck: true);
            var view = f.View(draft);
            Check(view.IsIgnoredDraft && view.Error is null && view.Blockers.Count == 0 &&
                view.HumanActions.Count == 0 && view.Gates.Count == 0, "Ignored draft was polled or classified for attention");
            Check(f.View(normal).Lane == Lane.Blocked && !f.View(normal).IsIgnoredDraft, "Non-draft changed");
            Check(f.Patches.Count == 0 && !(await f.Service.RestartMergeAsync(draft.Key)).Requested, "Ignored draft had merge activity");
            try { await f.Service.GetCopilotSourceAsync(draft.Key); throw new Exception("Ignored draft started Fix"); }
            catch (InvalidOperationException ex) { Check(ex.Message.Contains("monitored"), "Fix failed for another reason"); }
        });
        await test("draft ignore defaults off and enabling preserves published and back-to-draft transitions", async () =>
        {
            using var f = new Fixture();
            var p = f.Add(); p.Draft = true;
            var peer = f.Add(id: 2);
            await f.Service.RefreshAsync();
            Check(!f.View(p).IsIgnoredDraft && f.View(p).Lane == Lane.NeedsHuman &&
                f.View(p).HumanActions.Contains("publish"), "Default draft behavior changed");
            f.Store.Current.IgnoreDrafts = true;
            f.Service.ApplyMonitoringSettings();
            Check(f.View(p).IsIgnoredDraft && f.View(p).HumanActions.Count == 0, "Setting did not immediately suppress attention");
            var events = new List<PrView>();
            f.Service.LaneChanged += (pr, _) => events.Add(pr);
            p.Draft = false;
            await f.Service.RefreshAsync();
            Check(!f.View(p).IsIgnoredDraft && f.View(p).Lane == f.View(peer).Lane &&
                !f.View(p).HumanActions.Contains("publish") && f.View(p).Gates.Count > 0, "Publishing did not restore monitoring");
            p.Draft = true; p.MergeStatus = "conflicts";
            await f.Service.RefreshAsync();
            Check(f.View(p).IsIgnoredDraft && events.All(v => !v.IsIgnoredDraft), "Returning to draft notified");
            events.Clear();
            f.FailLists.Add(p.Repo);
            await f.Service.RefreshAsync();
            Check(events.Count == 0, "Failed list emitted draft attention");
            f.FailLists.Clear();
            f.Store.Current.IgnoreDrafts = false;
            f.Service.ApplyMonitoringSettings();
            await f.Service.RefreshAsync();
            Check(!f.View(p).IsIgnoredDraft && f.View(p).Lane == Lane.Blocked, "Turning off ignore did not restore blocked draft");
        });
        await test("merge preflight returning to draft never PATCHes and suppresses cached attention", async () =>
        {
            using var f = new Fixture();
            f.Store.Current.IgnoreDrafts = true;
            var p = f.Add(); p.Preview = Fixture.New;
            f.BeforePrRead = (pr, n) => { if (n == 2) pr.Draft = true; };
            await f.Service.RefreshAsync();
            Check(f.Patches.Count == 0 && f.View(p).IsDraft && f.View(p).IsIgnoredDraft &&
                f.View(p).HumanActions.Count == 0, "Fresh back-to-draft preflight wrote or retained attention");
        });
        await test("draft discovered by fresh row read is excluded before policy polling and actions", async () =>
        {
            using var f = new Fixture();
            f.Store.Current.IgnoreDrafts = true;
            var p = f.Add();
            await f.Service.RefreshAsync();
            p.Draft = true;
            await f.Service.RefreshOneAsync(p.Key);
            Check(f.View(p).IsIgnoredDraft && f.View(p).Gates.Count == 0, "Single-row refresh monitored a draft");
            try { await f.Service.SetAutoCompleteAsync(p.Key, true); throw new Exception("Ignored draft auto-completed"); }
            catch (InvalidOperationException ex) { Check(ex.Message.Contains("ignored"), "Unexpected action error"); }
            Check(f.Patches.Count == 0, "Ignored draft write escaped");
        });
        foreach (var action in new[] { "auto", "cancelAuto", "publish", "requeue" })
            await test($"fresh ignored draft blocks native {action} write", async () =>
            {
                using var f = new Fixture();
                f.Store.Current.IgnoreDrafts = true;
                var p = f.Add();
                await f.Service.RefreshAsync();
                p.Draft = true;
                try
                {
                    switch (action)
                    {
                        case "auto": await f.Service.SetAutoCompleteAsync(p.Key, true); break;
                        case "cancelAuto": await f.Service.SetAutoCompleteAsync(p.Key, false); break;
                        case "publish": await f.Service.PublishAsync(p.Key); break;
                        case "requeue": await f.Service.RequeueAsync(p.Key, "offline-evaluation"); break;
                    }
                    throw new Exception("Ignored draft write accepted");
                }
                catch (InvalidOperationException ex) { Check(ex.Message.Contains("ignored"), "Unexpected action error"); }
                Check(f.Patches.Count == 0 && f.Requeues == 0, "Ignored draft write escaped");
            });
        foreach (var failure in new[] { "503", "transport", "timeout" })
            await test($"build requeue {failure} is uncertain without replay", async () =>
            {
                using var f = new Fixture();
                var p = f.Add();
                await f.Service.RefreshAsync();
                f.RequeueResponse = () => failure switch
                {
                    "transport" => throw new HttpRequestException("connection lost"),
                    "timeout" => throw new TaskCanceledException("request timed out"),
                    _ => HttpStatusCode.ServiceUnavailable,
                };
                try { await f.Service.RequeueAsync(p.Key, "ci"); throw new Exception("Uncertain request reported success"); }
                catch (InvalidOperationException ex)
                {
                    Check(ex.Message.Contains("may have accepted") && ex.Message.Contains("Refresh and check the build") &&
                        ex.InnerException is not null && ex.Message.Contains(ex.InnerException.Message), "Missing uncertainty, guidance or failure detail");
                }
                Check(f.Requeues == 1, "Ambiguous re-queue was not sent exactly once");
            });
        foreach (var status in new[] { HttpStatusCode.Forbidden, HttpStatusCode.TooManyRequests })
            await test($"build requeue {status} preserves rejection without replay", async () =>
            {
                using var f = new Fixture { RequeueResponse = () => status };
                var p = f.Add();
                await f.Service.RefreshAsync();
                try { await f.Service.RequeueAsync(p.Key, "ci"); throw new Exception("Rejected request reported success"); }
                catch (AdoException ex)
                {
                    Check(ex.Status == status && ex.Message == $"{(int)status} {status}: policy unavailable", "Rejection changed");
                }
                Check(f.Requeues == 1, "Rejected re-queue was retried");
            });
        await test("build requeue refreshes the row after acceptance", async () =>
        {
            using var f = new Fixture();
            var p = f.Add();
            await f.Service.RefreshAsync();
            f.RequeueResponse = () =>
            {
                f.Policies.Add(JsonNode.Parse("""{"evaluationId":"ci","status":"queued","configuration":{"isBlocking":true,"type":{"id":"0609b952-1397-4640-95ec-e00a01b2c241","displayName":"Build"}}}"""));
                return HttpStatusCode.Accepted;
            };
            await f.Service.RequeueAsync(p.Key, "ci");
            Check(f.Requeues == 1 && f.View(p).Policies.Single() is { EvaluationId: "ci", Status: "queued" }, "Missing refreshed build policy");
        });
        await test("build requeue distinguishes accepted request from failed refresh without replay", async () =>
        {
            using var f = new Fixture();
            var p = f.Add();
            await f.Service.RefreshAsync();
            f.FailPrs.Add(p.Key);
            try { await f.Service.RequeueAsync(p.Key, "ci"); throw new Exception("Failed refresh reported success"); }
            catch (InvalidOperationException ex)
            {
                Check(ex.Message.Contains("ADO accepted") && ex.Message.Contains("refresh failed") &&
                    ex.Message.Contains("Refresh and check the build") && ex.Message.Contains("PR read denied"), "Wrong read-back failure");
            }
            Check(f.Requeues == 1, "Refresh failure replayed the request");
        });
        await test("merge re-check sends exact restart PATCH and follows authoritative fresh results", async () =>
        {
            using var f = new Fixture();
            var p = f.Add();
            await f.Service.RefreshAsync();
            Check(f.Patches.Count == 0, "Fresh baseline must not restart");
            p.Preview = Fixture.New;
            var snapshots = new List<Snapshot>();
            f.Service.Changed += snapshots.Add;
            await f.Service.RefreshAsync();
            Check(f.Patches.SequenceEqual([p.Key]), "Cadence did not send exactly one selected restart");
            Check(f.View(p).MergeRecheckPending && f.View(p).Gates["merge"].State == "pending", "Accepted restart not visible");
            Check(f.Service.Current.MergeCheckStatus!.Contains("1 PR with accepted requests"), "Accepted count missing");
            Check(snapshots.First(s => !s.Refreshing).Prs.Single().Gates["merge"].Label == "Retry scheduled",
                "The dashboard did not publish the older result before re-checking");
            await f.Service.RefreshAsync();
            Check(f.Patches.Count == 1, "Queued computation restarted");
            f.Complete(p);
            await f.Service.RefreshAsync();
            Check(!f.View(p).MergeRecheckPending &&
                f.View(p).Gates["merge"].Label == "Clean", "Fresh terminal result was not consumed");
            Check(f.View(p).MergeRecheckRequestedAt is not null, "Last request evidence was lost");
        });

        await test("missing merge preview commit recovers when both current refs are known", async () =>
        {
            using var f = new Fixture();
            var p = f.Add(); p.Preview = null;
            f.ReturnQueued = false;
            await f.Service.RefreshAsync();
            Check(f.Patches.SequenceEqual([p.Key]), "Missing preview target did not restart");
            Check(f.View(p).Gates["merge"].Label == "Waiting for ADO", "Missing preview did not expose recovery status");
        });

        await test("merge trigger followed by authoritative succeeded GET publishes Clean without waiting for another refresh", async () =>
        {
            using var f = new Fixture();
            var p = f.Add(); p.Preview = Fixture.New;
            f.BeforePrRead = (pr, n) => { if (n == 3) f.Complete(pr); };
            await f.Service.RefreshAsync();
            var view = f.View(p);
            Check(f.Patches.SequenceEqual([p.Key]) && view.MergeStatus == "succeeded" && !view.MergeRecheckAwaitingEvidence &&
                !view.MergeRecheckPending && view.Gates["merge"].Label == "Clean" && view.Lane == Lane.NeedsHuman,
                "Accepted trigger masked its authoritative completed GET result in the first snapshot");
            Check(view.MergeRecheckRequestedAt == f.Clock.GetUtcNow(), "Trigger timestamp was lost");
            await f.Service.RefreshAsync();
            Check(f.Patches.Count == 1, "Completed result invented another merge trigger");
        });

        await test("merge dashboard and acceptance publish before held read-back, and an unchanged response never means queued", async () =>
        {
            using var f = new Fixture();
            var p = f.Add(); p.Preview = Fixture.New; f.ReturnQueued = false;
            f.HoldReadBack = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var snapshots = new List<Snapshot>();
            f.Service.Changed += snapshots.Add;
            var refresh = f.Service.RefreshAsync();
            try
            {
                await f.ReadBackEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                var dashboard = snapshots.First(s => !s.Refreshing);
                Check(!dashboard.Prs.Single().MergeRecheckAwaitingEvidence && dashboard.Prs.Single().Gates["merge"].Label == "Retry scheduled",
                    "Initial snapshot was delayed or mutated after publication");
                Check(f.View(p).MergeRecheckAwaitingEvidence && !f.View(p).MergeRecheckPending &&
                    f.Service.Current.MergeCheckStatus!.Contains("1 PR with accepted requests, 1 awaiting ADO evidence, 0 queued by ADO"),
                    "Acceptance did not publish independently of ADO evaluation");
            }
            finally { f.HoldReadBack.TrySetResult(); await refresh; }
            Check(f.Patches.SequenceEqual([p.Key]) && f.View(p).MergeRecheckAwaitingEvidence &&
                f.View(p).Gates["merge"].Label == "Waiting for ADO", "Unchanged PATCH/read-back invented a new evaluation");
            Check(!(await f.Service.RestartMergeAsync(p.Key)).Requested && f.Patches.Count == 1,
                "Manual request duplicated a recently accepted write with no read-back evidence");
        });

        await test("merge read-back for a just-superseded target is not Clean and rechecks the latest target once", async () =>
        {
            using var f = new Fixture();
            var p = f.Add();
            f.Heads[p.Repo] = Fixture.New;
            f.BeforePrRead = (pr, n) =>
            {
                if (n != 3) return;
                f.Complete(pr);
                f.Heads[pr.Repo] = new string('c', 40);
            };
            await f.Service.RefreshAsync();
            Check(f.View(p).Gates["merge"].Label == "Retry scheduled" && !f.View(p).MergeRecheckAwaitingEvidence,
                "ADO completed an evaluation, but it no longer matched the current target");
            await f.Service.RefreshAsync();
            Check(f.Patches.SequenceEqual([p.Key, p.Key]) && f.View(p).MergeRecheckPending,
                "Superseded evaluation did not lead to a single latest-target recheck");
            f.Complete(p);
            await f.Service.RefreshAsync();
            Check(f.View(p).Gates["merge"].Label == "Clean" && f.Patches.Count == 2, "Latest clean preview was not retained");
        });

        await test("merge refresh bounds writes and carries remaining older conflicts into the next refresh", async () =>
        {
            using var f = new Fixture();
            var clean = f.Add(); clean.Preview = Fixture.New;
            var conflicts = Enumerable.Range(2, 5).Select(id =>
            {
                var p = f.Add(id: id); p.MergeStatus = "conflicts"; p.Source = Fixture.New; return p;
            }).ToArray();
            await f.Service.RefreshAsync();
            Check(f.Patches.Count == 4 && f.Patches.All(key => conflicts.Any(p => p.Key == key)),
                "Recheck batch was unbounded or wrote clean previews ahead of older conflicts");
            await f.Service.RefreshAsync();
            Check(f.Patches.Count == 6 && f.Patches.Distinct().Count() == 6 && f.Patches.Last() == clean.Key,
                "Deferred rows did not proceed on the next refresh or already-queued rows restarted");
        });

        foreach (var status in new[] { "queued", "notSet" })
            await test($"merge {status} exposes human requirements in the first snapshot and never restarts pending state", async () =>
            {
                using var f = new Fixture();
                var p = f.Add(); p.MergeStatus = status; p.Preview = Fixture.New; p.Draft = true;
                await f.Service.RefreshAsync(forceMergeCheck: true);
                Check(f.View(p).Lane == Lane.NeedsHuman && f.View(p).HumanActions.Contains("publish") &&
                    f.View(p).HumanActions.Contains("autocomplete") && f.View(p).Waiting.Count == 0 &&
                    f.View(p).Gates["merge"].Label == (status == "queued" ? "Queued" : "Unknown"),
                    "First pending snapshot hid available human actions");
                var manual = await f.Service.RestartMergeAsync(p.Key);
                f.Clock.Advance(TimeSpan.FromHours(1));
                await f.Service.RefreshAsync(forceMergeCheck: true);
                Check(!manual.Requested && f.Patches.Count == 0, "Pending/unset merge was cancelled or restarted");
            });

        foreach (var incomplete in new[] { false, true })
        await test($"accepted merge trigger with failed or incomplete follow-up GET reports read error without retrying early (incomplete={incomplete})", async () =>
        {
            using var f = new Fixture();
            var p = f.Add(); p.Preview = Fixture.New; f.ReturnQueued = false;
            f.BeforePrRead = (pr, n) =>
            {
                if (n != 3) return;
                if (incomplete) pr.Status = "";
                else f.FailPrs.Add(pr.Key);
            };
            await f.Service.RefreshAsync();
            Check(f.Patches.Count == 1 && f.View(p).MergeRecheckRequestedAt == f.Clock.GetUtcNow() &&
                f.View(p).MergeRecheckError is null && f.View(p).MergeCheckError!.Contains("ADO accepted") &&
                f.View(p).Gates["merge"].Label == "Check error" && f.Service.Current.MergeCheckStatus!.Contains("1 PR with accepted requests"),
                "Failed post-trigger read became a failed trigger or a clean preview");
            f.FailPrs.Clear(); f.BeforePrRead = null; p.Status = "active";
            f.Clock.Advance(TimeSpan.FromSeconds(120));
            await f.Service.RefreshAsync();
            Check(f.Patches.Count == 1 && f.View(p).MergeCheckError is null && f.View(p).Gates["merge"].Label == "Waiting for ADO",
                "Read-back recovery eagerly duplicated an accepted trigger");
            f.Clock.Advance(TimeSpan.FromMinutes(8));
            await f.Service.RefreshAsync();
            Check(f.Patches.Count == 2 && f.View(p).Gates["merge"].Label == "Waiting for ADO", "Accepted trigger did not retain retry cadence");
        });

        foreach (var missing in new[] { false, true })
            await test($"merge target {(missing ? "missing" : "read failure")} is explicit and recovery retries before the next cadence", async () =>
            {
                using var f = new Fixture();
                var p = f.Add(); p.Preview = Fixture.New;
                f.HeadFailure = missing ? HttpStatusCode.OK : HttpStatusCode.Forbidden;
                await f.Service.RefreshAsync();
                Check(f.Patches.Count == 0 && f.View(p).MergeCheckError is not null, "Unverified target silently accepted");
                Check(f.View(p).Gates["merge"].Label == "Check error" && f.Service.Current.MergeCheckStatus!.Contains("1 with re-check/ref errors"), "Target error not visible");
                f.HeadFailure = null;
                f.Clock.Advance(TimeSpan.FromSeconds(120));
                await f.Service.RefreshAsync();
                Check(f.Patches.SequenceEqual([p.Key]), "Detection recovery incorrectly waited another merge interval");
            });

        await test("explicit merge sweep includes clean previews and shares their initial exact target ref read", async () =>
        {
            using var f = new Fixture();
            var a = f.Add(); var b = f.Add(id: 2);
            await f.Service.RefreshAsync();
            var reads = f.HeadReads;
            int firstReads = 0;
            f.Service.Changed += s => { if (!s.Refreshing && firstReads == 0) firstReads = f.HeadReads; };
            await f.Service.RefreshAsync(forceMergeCheck: true);
            Check(f.Patches.Order().SequenceEqual(new[] { a.Key, b.Key }.Order()), "Forced sweep was restricted to stale rows");
            Check(firstReads == reads + 1, "First snapshot did not share the same target lookup");
            Check(f.PatchBodies.All(body => body.AsObject().Count == 1 &&
                JsonNode.DeepEquals(body["mergeOptions"], Fixture.Options)), "Restart changed merge or completion options");
        });

        await test("earlier source-only merge conflict is prioritized but a current conflict is never restarted", async () =>
        {
            using var f = new Fixture();
            var conflict = f.Add(); conflict.MergeStatus = "conflicts"; conflict.Source = Fixture.New;
            var peer = f.Add(id: 2);
            peer.Preview = Fixture.New;
            var latest = f.Add(id: 3); latest.MergeStatus = "conflicts";
            f.ReturnQueued = false;
            await f.Service.RefreshAsync(forceMergeCheck: true);
            Check(f.Patches.SequenceEqual([conflict.Key, peer.Key]), "A stale conflict was not prioritized or a current conflict was restarted");
            Check(f.View(conflict).Gates["merge"].Label == "Waiting for ADO" && f.View(conflict).Blockers.Count == 0 &&
                f.View(conflict).HumanActions.Contains("autocomplete") && f.View(conflict).MergeRecheckAwaitingEvidence,
                "Earlier source-only conflict was shown as a blocker, clean or queued");
            Check(f.View(latest).Gates["merge"].Label == "Conflicts" && f.View(latest).Lane == Lane.Blocked,
                "Matching source and target conflict did not block");
            f.Clock.Advance(TimeSpan.FromMinutes(10));
            await f.Service.RefreshAsync();
            Check(f.Patches.Count(k => k == conflict.Key) == 2, "Unchanged older conflict did not get its bounded retry");
            for (var i = 0; i < 2; i++)
            {
                f.Clock.Advance(TimeSpan.FromHours(1));
                await f.Service.RefreshAsync(forceMergeCheck: true);
            }
            Check(f.Patches.Count(k => k == conflict.Key) == 4 && !f.Patches.Contains(latest.Key),
                "Spaced stale recovery or current conflict exclusion was not respected");
            f.Complete(conflict); conflict.MergeStatus = "conflicts";
            await f.Service.RefreshAsync();
            Check(f.View(conflict).Gates["merge"].Label == "Conflicts" && !f.View(conflict).MergeRecheckAwaitingEvidence,
                "Latest conflict did not replace Earlier conflict");
        });

        await test("merge conflict with missing source evidence is unverified and keeps other blockers", async () =>
        {
            using var f = new Fixture();
            var p = f.Add(); p.MergeStatus = "conflicts"; p.SourcePreview = null;
            f.Policies.Add(JsonNode.Parse("""{"evaluationId":"ci","status":"rejected","configuration":{"isBlocking":true,"type":{"id":"0609b952-1397-4640-95ec-e00a01b2c241","displayName":"Build"}}}"""));
            await f.Service.RefreshAsync(forceMergeCheck: true);
            Check(f.View(p).Gates["merge"].Label == "Queued" && f.View(p).Lane == Lane.Blocked &&
                f.View(p).Blockers.Count == 1 && f.View(p).Blockers[0].StartsWith("Build failed:") && f.Patches.Count == 1,
                "Unverified conflict either became a blocker or hid the real build failure");
        });

        await test("merge verifies a fork from its own source ref, not the target repo's similarly named branch", async () =>
        {
            using var f = new Fixture();
            var p = f.Add(); p.Fork = "offline-fork"; p.Source = Fixture.New; p.MergeStatus = "conflicts";
            f.ReturnQueued = false;
            await f.Service.RefreshAsync();
            string? message = null;
            var bridge = new Bridge(f.Service, f.Store, json => { message = json; return Task.CompletedTask; }, _ => { });
            await bridge.PushSnapshotAsync(f.Service.Current);
            Check(JsonNode.Parse(message!)?["data"]?["prs"]?[0]?["isFork"]?.GetValue<bool>() == true,
                "The dashboard did not identify a fork source");
            Check(f.Patches.SequenceEqual([p.Key]) && f.View(p).Gates["merge"].Label == "Waiting for ADO",
                "The fork source commit was ignored or read from the target repo");
            f.DenyFork = true;
            f.Clock.Advance(TimeSpan.FromMinutes(10));
            await f.Service.RefreshAsync();
            Check(f.Patches.Count == 1 && f.View(p).Gates["merge"].Label == "Check error" &&
                f.View(p).MergeCheckError!.Contains("Cannot verify merge source"),
                "Unreadable fork source allowed a current blocker or an automatic retry");
        });

        await test("a current conflict supersedes a failed stale restart and stops automatic retries", async () =>
        {
            using var f = new Fixture();
            var p = f.Add(); p.Preview = Fixture.New;
            f.PatchFailure = HttpStatusCode.ServiceUnavailable;
            await f.Service.RefreshAsync();
            f.Complete(p); p.MergeStatus = "conflicts"; f.PatchFailure = null;
            f.Clock.Advance(TimeSpan.FromHours(1));
            await f.Service.RefreshOneAsync(p.Key);
            await f.Service.RefreshAsync(forceMergeCheck: true);
            await f.Service.RefreshAsync();
            var view = f.View(p);
            Check(f.Patches.SequenceEqual([p.Key]) && !view.MergeRecheckPending && view.Gates["merge"].Label == "Conflicts",
                "Conflict kept an automatic retry alive or was shown as checking");
            Check(view.MergeRecheckError is null, "Superseded restart error survived a verified current conflict");
        });

        await test("conflicts replace an accepted stale result but a deliberate manual recheck remains available", async () =>
        {
            using var f = new Fixture();
            var p = f.Add(); p.Preview = Fixture.New; f.ReturnQueued = false;
            await f.Service.RefreshAsync();
            Check(!f.View(p).MergeRecheckPending && f.View(p).Gates["merge"].Label == "Waiting for ADO", "Accepted stale result invented pending state");
            f.Complete(p); p.MergeStatus = "conflicts";
            await f.Service.RefreshOneAsync(p.Key);
            await f.Service.RefreshAsync(forceMergeCheck: true);
            Check(f.Patches.Count == 1 && !f.View(p).MergeRecheckPending && f.View(p).Gates["merge"].Label == "Conflicts",
                "Observed conflicts retained a stale pending restart");
            f.ReturnQueued = true;
            var result = await f.Service.RestartMergeAsync(p.Key);
            Check(result.Requested && f.Patches.SequenceEqual(new[] { p.Key, p.Key }) &&
                f.View(p).MergeRecheckPending, "Conflict exclusion incorrectly blocked the explicit manual command");
        });

        await test("target advancement rechecks only affected earlier previews, not clean rows or unrelated repos", async () =>
        {
            using var f = new Fixture();
            var a = f.Add(); var b = f.Add("repo-two"); var c = f.Add(id: 3);
            await f.Service.RefreshAsync();
            f.Heads["repo-one"] = Fixture.New;
            c.Preview = Fixture.New; // ADO already evaluated the current revisions for this peer.
            await f.Service.RefreshAsync();
            Check(f.Patches.SequenceEqual([a.Key]), "Target movement did not stay scoped to the affected preview");
            foreach (var p in new[] { a, b, c }) f.Complete(p);
            await f.Service.RefreshAsync();
            await f.Service.RefreshAsync();
            Check(f.Patches.Count == 1, "Unchanged target refs caused a restart loop");
        });

        await test("last watched PR completion does not trigger a restart for an unrelated current preview", async () =>
        {
            using var f = new Fixture();
            var merged = f.Add(); var survivor = f.Add("repo-two");
            await f.Service.RefreshAsync();
            merged.Status = "completed";
            f.Heads["repo-one"] = Fixture.New;
            await f.Service.RefreshAsync();
            Check(f.Patches.Count == 0 && f.View(survivor).Gates["merge"].Label == "Clean", "Merge of last watched PR affected the other repo");
            Check(f.Service.Current.Prs.All(p => p.Key != merged.Key), "Completed PR retained");
        });

        await test("hides, lane changes, filters, missing rows and failed/incomplete refreshes cannot invent a merge", async () =>
        {
            using var f = new Fixture();
            var a = f.Add(); var b = f.Add("repo-two");
            await f.Service.RefreshAsync();
            a.Draft = true;
            await f.Service.RefreshAsync(); // Awaiting completion -> Needs Human, with unchanged target.
            f.Store.Update(s => s.Hidden.Add(a.Key));
            await f.Service.RefreshAsync();
            f.FailLists.Add("repo-two");
            await f.Service.RefreshAsync();
            f.FailLists.Clear();
            b.Author = "not-watched";
            await f.Service.RefreshAsync();
            f.Store.Update(s => s.Repos.RemoveAll(r => r.Repo == "repo-two"));
            await f.Service.RefreshAsync();
            Check(f.Patches.Count == 0, "UI visibility or missing/error rows were treated as merges");
        });

        await test("hidden and error PRs are never restarted, while force work survives incomplete repo refresh", async () =>
        {
            using var f = new Fixture();
            var a = f.Add(); var hidden = f.Add(id: 2); var bad = f.Add(id: 3); var other = f.Add("repo-two");
            f.Store.Update(s => s.Hidden.Add(hidden.Key));
            await f.Service.RefreshAsync();
            f.FailPrs.Add(bad.Key); f.FailLists.Add("repo-two");
            f.Heads["repo-one"] = Fixture.New;
            await f.Service.RefreshAsync(forceMergeCheck: true);
            Check(f.Patches.SequenceEqual([a.Key]), "Hidden/error rows included in a sweep");
            f.FailPrs.Clear(); f.FailLists.Clear();
            await f.Service.RefreshAsync();
            Check(f.Patches.Order().SequenceEqual(new[] { a.Key, bad.Key, other.Key }.Order()), "Deferred forced work lost on failure");
            Check(!f.Patches.Contains(hidden.Key), "Hidden PR restarted during recovery");
        });

        foreach (var status in new[] { "queued", "notSet" })
            await test($"in-flight {status} previews are not cancelled by periodic or forced sweeps", async () =>
            {
                using var f = new Fixture();
                var p = f.Add(); p.Preview = Fixture.New; p.MergeStatus = status;
                await f.Service.RefreshAsync(forceMergeCheck: true);
                var manual = await f.Service.RestartMergeAsync(p.Key);
                f.Clock.Advance(TimeSpan.FromHours(1));
                await f.Service.RefreshAsync();
                Check(f.Patches.Count == 0 && !manual.Requested && manual.Message.Contains("not restarted"), "In-flight job was cancelled or falsely reported requested");
                f.Complete(p);
                await f.Service.RefreshAsync();
                Check(f.Patches.SequenceEqual([p.Key]), "Deferred force sweep was lost");
            });

        await test("fresh preflight protects a PR that queued, conflicted or completed after the list/build read", async () =>
        {
            foreach (var state in new[] { "queued", "conflicts", "completed" })
            {
                using var f = new Fixture();
                var p = f.Add(); p.Preview = Fixture.New;
                f.BeforePrRead = (pr, n) =>
                {
                    if (n != 2) return;
                    if (state == "completed") pr.Status = state;
                    else
                    {
                        if (state == "conflicts") f.Complete(pr);
                        pr.MergeStatus = state;
                    }
                };
                await f.Service.RefreshAsync();
                Check(f.Patches.Count == 0 && f.Service.Current.MergeCheckStatus!.Contains("0 PRs with accepted requests"), "Preflight race sent a restart or claimed success");
                if (state == "completed") Check(f.Service.Current.Prs.Count == 0, "Completed PR not removed");
                if (state == "conflicts") Check(!f.View(p).MergeRecheckPending && f.View(p).Gates["merge"].Label == "Conflicts",
                    "Fresh conflict was displayed as a queued restart");
            }
        });

        await test("failed restart is not transport-retried, remains visible, and retries on refresh rather than waiting ten minutes", async () =>
        {
            using var f = new Fixture();
            var p = f.Add(); p.Preview = Fixture.New;
            f.PatchFailure = HttpStatusCode.ServiceUnavailable;
            await f.Service.RefreshAsync();
            Check(f.Patches.SequenceEqual([p.Key]), "Write had an automatic HTTP retry");
            Check(f.View(p).MergeRecheckError!.Contains("503") && !f.View(p).MergeRecheckPending, "Failure swallowed or reported as queued");
            Check(f.View(p).Gates["merge"].Label == "Check error" && f.Service.Current.MergeCheckStatus!.Contains("0 PRs with accepted requests"), "Failure feedback incorrect");
            await f.Service.RefreshAsync();
            Check(f.Patches.Count == 1, "Retry backoff ignored");
            f.PatchFailure = null;
            f.Clock.Advance(TimeSpan.FromSeconds(120));
            await f.Service.RefreshAsync();
            Check(f.Patches.Count == 2 && f.View(p).MergeRecheckError is null && f.View(p).MergeRecheckPending, "Refresh did not retry/clear error");
        });

        await test("failed manual preflight preserves the accepted merge recheck cooldown and visible error", async () =>
        {
            using var f = new Fixture();
            var p = f.Add(); p.Preview = Fixture.New; f.ReturnQueued = false;
            await f.Service.RefreshAsync();
            var requestedAt = f.View(p).MergeRecheckRequestedAt;
            var retryAt = f.View(p).MergeRecheckRetryAt;
            f.Clock.Advance(TimeSpan.FromMinutes(1));
            f.BeforePrRead = (pr, read) => { if (pr == p && read == 5) f.FailPrs.Add(pr.Key); };
            try
            {
                await f.Service.RestartMergeAsync(p.Key);
                throw new Exception("Manual preflight failure was swallowed");
            }
            catch (InvalidOperationException ex) { Check(ex.Message.Contains("403"), "Manual preflight error lost its cause"); }
            Check(f.Patches.Count == 1 && f.View(p).MergeRecheckError!.Contains("403") &&
                f.View(p).Gates["merge"].Detail!.Contains("403"), "Failed preflight erased or hid the genuine error");
            f.FailPrs.Clear();
            await f.Service.RefreshOneAsync(p.Key);
            Check(f.View(p).MergeRecheckRequestedAt == requestedAt && f.View(p).MergeRecheckRetryAt == retryAt &&
                f.View(p).MergeRecheckAwaitingEvidence && f.View(p).MergeRecheckError!.Contains("403"),
                "Read recovery shortened the accepted cooldown or erased request/error evidence");
            f.Clock.Advance(TimeSpan.FromMinutes(3));
            await f.Service.RefreshAsync();
            Check(f.Patches.Count == 1 && f.View(p).MergeRecheckError!.Contains("403"),
                "Automatic retry bypassed the accepted cooldown or hid the error");
            f.Clock.Advance(TimeSpan.FromMinutes(6));
            await f.Service.RefreshAsync();
            Check(f.Patches.Count == 2 && f.View(p).MergeRecheckRequestedAt == f.Clock.GetUtcNow() &&
                f.View(p).MergeRecheckError is null, "Automatic retry did not resume at the accepted deadline and clear the error");
        });

        await test("failed manual preflight applies completion observed by its build before choosing retry backoff", async () =>
        {
            using var f = new Fixture();
            var p = f.Add(); p.Preview = Fixture.New; f.ReturnQueued = false;
            await f.Service.RefreshAsync();
            var requestedAt = f.View(p).MergeRecheckRequestedAt;
            f.Clock.Advance(TimeSpan.FromMinutes(1));
            f.Complete(p);
            p.Source = Fixture.New;
            f.BeforePrRead = (pr, read) => { if (pr == p && read == 5) f.FailPrs.Add(pr.Key); };
            try
            {
                await f.Service.RestartMergeAsync(p.Key);
                throw new Exception("Manual preflight failure was swallowed");
            }
            catch (InvalidOperationException ex) { Check(ex.Message.Contains("403"), "Manual preflight error lost its cause"); }
            var view = f.View(p);
            Check(f.Patches.Count == 1 && !view.MergeRecheckAwaitingEvidence &&
                view.MergeRecheckRequestedAt == requestedAt && view.MergeRecheckError!.Contains("403") &&
                view.MergeRecheckRetryAt == f.Clock.GetUtcNow().AddSeconds(120),
                "Fresh build completion was applied after choosing the failure deadline");
            f.FailPrs.Clear();
            await f.Service.RefreshAsync();
            Check(f.Patches.Count == 1 && f.View(p).MergeRecheckError!.Contains("403"),
                "Failure backoff was bypassed or its error hidden");
            f.Clock.Advance(TimeSpan.FromSeconds(120));
            await f.Service.RefreshAsync();
            Check(f.Patches.Count == 2 && f.View(p).MergeRecheckError is null,
                "New revisions inherited the completed request's longer cooldown");
        });

        await test("failed restart for new revisions uses short backoff after an accepted merge evaluation completes", async () =>
        {
            using var f = new Fixture();
            var p = f.Add(); p.Preview = Fixture.New; f.ReturnQueued = false;
            await f.Service.RefreshAsync();
            f.Clock.Advance(TimeSpan.FromMinutes(1));
            f.Complete(p);
            await f.Service.RefreshOneAsync(p.Key);
            Check(!f.View(p).MergeRecheckAwaitingEvidence, "Completed evaluation still awaits evidence");
            f.Clock.Advance(TimeSpan.FromMinutes(1));
            p.Source = Fixture.New;
            f.PatchFailure = HttpStatusCode.Forbidden;
            await f.Service.RefreshAsync();
            Check(f.Patches.Count == 2 && f.View(p).MergeRecheckError!.Contains("403") &&
                f.View(p).MergeRecheckRetryAt == f.Clock.GetUtcNow().AddSeconds(120),
                "A completed older request delayed failure recovery for new revisions");
            f.PatchFailure = null;
            f.Clock.Advance(TimeSpan.FromSeconds(120));
            await f.Service.RefreshAsync();
            Check(f.Patches.Count == 3 && f.View(p).MergeRecheckError is null,
                "New revisions did not retry after the ordinary failure backoff");
        });

        await test("failed force sweep retries even when preview was clean; another successful row is not repeated", async () =>
        {
            using var f = new Fixture();
            var a = f.Add(); var b = f.Add(id: 2);
            await f.Service.RefreshAsync();
            f.PatchFailureKey = a.Key; f.PatchFailure = HttpStatusCode.Forbidden;
            await f.Service.RefreshAsync(forceMergeCheck: true);
            f.Complete(b);
            f.PatchFailure = null; f.Clock.Advance(TimeSpan.FromSeconds(120));
            await f.Service.RefreshAsync();
            Check(f.Patches.Count(k => k == a.Key) == 2 && f.Patches.Count(k => k == b.Key) == 1, "Force retry lost or healthy PR repeated");
        });

        await test("accepted stale merge results expose human-only requirements immediately and retain nonduplicative cadence", async () =>
        {
            using var f = new Fixture();
            var p = f.Add(); p.Preview = Fixture.New;
            f.ReturnQueued = false;
            foreach (var (name, status) in new[] { ("Build", "approved"), ("Minimum reviewers", "approved"),
                ("Status", "approved"), ("Work item linking", "approved"), ("Proof of Presence", "rejected"),
                ("Merge strategy", "rejected") })
                f.Policies.Add(new JsonObject
                {
                    ["evaluationId"] = name, ["status"] = status,
                    ["configuration"] = new JsonObject { ["isBlocking"] = true,
                        ["type"] = new JsonObject { ["id"] = "offline", ["displayName"] = name } },
                });
            await f.Service.RefreshAsync();
            Check(!f.View(p).MergeRecheckPending && f.View(p).Lane == Lane.NeedsHuman &&
                f.View(p).Gates["merge"].Label == "Waiting for ADO", "Initial accepted stale result hid human attention");
            for (var minutes = 2; minutes <= 40; minutes += 2)
            {
                f.Clock.Advance(TimeSpan.FromSeconds(120));
                await f.Service.RefreshAsync();
                var view = f.View(p);
                Check(f.Patches.Count == (minutes < 10 ? 1 : minutes < 40 ? 2 : 3), "Stale retries ignored fast or slow cadence");
                Check(!view.MergeRecheckPending && view.MergeRecheckAwaitingEvidence && view.Gates["merge"].State == "na" &&
                    view.Gates["merge"].Label == "Waiting for ADO" && view.MergeRecheckError is null,
                    "Repeated stale responses invented pending work or trigger failures");
                Check(view.Lane == Lane.NeedsHuman && view.Waiting.Count == 0 && view.Blockers.Count == 0 &&
                    view.HumanActions.Order().SequenceEqual(new[] { "autocomplete", "pop" }), "Stale bookkeeping hid human-only requirements");
                Check(f.Service.Current.MergeCheckStatus!.Contains("0 queued"), "Status summary invented running work");
            }
            var requestedAt = f.View(p).MergeRecheckRequestedAt;
            Check(requestedAt == f.Clock.GetUtcNow(), "Successful slow retry request timestamp was not retained");
            f.Complete(p);
            await f.Service.RefreshAsync();
            Check(f.Patches.Count == 3 && !f.View(p).MergeRecheckPending && !f.View(p).MergeRecheckAwaitingEvidence &&
                f.View(p).MergeRecheckError is null && f.View(p).Gates["merge"].Label == "Clean" &&
                f.View(p).MergeRecheckRequestedAt == requestedAt, "Late fresh result did not clear the warning or retain request evidence");
        });

        foreach (var status in new[] { "queued", "notSet" })
            await test($"accepted merge retry observes {status} without hiding human actions or permitting cancellation", async () =>
            {
                using var f = new Fixture();
                var p = f.Add(); p.Preview = Fixture.New; f.ReturnQueued = false;
                await f.Service.RefreshAsync();
                f.ReturnQueued = true;
                f.Clock.Advance(TimeSpan.FromMinutes(10));
                await f.Service.RefreshAsync();
                p.MergeStatus = status;
                for (var i = 0; i < 3; i++)
                {
                    f.Clock.Advance(TimeSpan.FromMinutes(10));
                    await f.Service.RefreshAsync();
                    var manual = await f.Service.RestartMergeAsync(p.Key);
                    Check(f.Patches.Count == 2 && !manual.Requested && f.View(p).MergeRecheckPending == (status == "queued") &&
                        f.View(p).Gates["merge"].Label == (status == "queued" ? "Queued" : "Unknown") && f.View(p).Lane == Lane.NeedsHuman,
                        "Observed in-flight retry was timed out, promoted or restarted");
                }
                f.Complete(p);
                await f.Service.RefreshAsync();
                Check(f.Patches.Count == 2 && !f.View(p).MergeRecheckPending &&
                    f.View(p).MergeRecheckError is null && f.View(p).Gates["merge"].Label == "Clean", "Actual completed retry was not consumed");
            });

        foreach (var (status, label) in new[] { ("failure", "Failed"), ("rejectedByPolicy", "Rejected") })
            await test($"terminal merge {status} replaces local pending even with a stale target and another accepted restart", async () =>
            {
                using var f = new Fixture();
                var p = f.Add(); p.Preview = Fixture.New; f.ReturnQueued = false;
                await f.Service.RefreshAsync();
                p.MergeStatus = status; p.MergeFailure = "Offline merge failure";
                f.Clock.Advance(TimeSpan.FromSeconds(120));
                await f.Service.RefreshOneAsync(p.Key);
                Check(!f.View(p).MergeRecheckPending && f.View(p).Lane == Lane.Blocked &&
                    f.View(p).Gates["merge"].Label == label, "Fresh terminal problem was hidden by local request grace");
                await f.Service.RefreshAsync(forceMergeCheck: true);
                Check(f.Patches.Count == 1 && !f.View(p).MergeRecheckPending &&
                    f.View(p).Lane == Lane.Blocked && f.View(p).Gates["merge"].Label == label,
                    "Cooldown was bypassed or real terminal status was masked");
                Check(f.View(p).Gates["merge"].Detail!.Contains(p.MergeFailure), "ADO's merge failure or policy rejection explanation was lost");
            });

        await test("stale merge result retains target read diagnostics until a verified completed preview arrives", async () =>
        {
            using var f = new Fixture();
            var p = f.Add(); p.Preview = Fixture.New; f.ReturnQueued = false;
            await f.Service.RefreshAsync();
            f.HeadFailure = HttpStatusCode.Forbidden;
            f.Clock.Advance(TimeSpan.FromMinutes(10));
            await f.Service.RefreshAsync();
            Check(!f.View(p).MergeRecheckPending && f.View(p).Gates["merge"].State == "warn" &&
                f.View(p).Gates["merge"].Detail!.Contains("Cannot verify merge target") &&
                f.View(p).MergeRecheckError is null && f.Service.Current.MergeCheckStatus!.Contains("1 with re-check/ref errors"),
                "Unverified terminal retry hid target errors or claimed it was running");
            f.HeadFailure = null; f.Complete(p);
            await f.Service.RefreshOneAsync(p.Key);
            Check(!f.View(p).MergeRecheckPending && f.View(p).MergeCheckError is null &&
                f.View(p).MergeRecheckError is null && f.View(p).Gates["merge"].Label == "Clean",
                "Verified late result did not clear only the expired-preview warning");
        });

        foreach (var (status, label) in new[] { ("failure", "Failed"), ("rejectedByPolicy", "Rejected"), ("conflicts", "Conflicts"), ("succeeded", "Clean") })
            foreach (var restartFailed in new[] { false, true })
                await test($"verified terminal merge {status} supersedes restart error={restartFailed}", async () =>
                {
                    using var f = new Fixture();
                    var p = f.Add(); p.Preview = Fixture.New; f.ReturnQueued = false;
                    await f.Service.RefreshAsync();
                    f.Clock.Advance(TimeSpan.FromMinutes(10));
                    if (restartFailed) f.PatchFailure = HttpStatusCode.ServiceUnavailable;
                    await f.Service.RefreshAsync();
                    f.PatchFailure = null;
                    f.Complete(p); p.MergeStatus = status; p.MergeFailure = "Offline terminal failure";
                    var requestedAt = f.View(p).MergeRecheckRequestedAt;
                    await f.Service.RefreshOneAsync(p.Key);
                    var view = f.View(p);
                    Check(!view.MergeRecheckPending && view.Lane == (status == "succeeded" ? Lane.NeedsHuman : Lane.Blocked) &&
                        view.Gates["merge"].Label == label, "Verified terminal result lost its actual merge state");
                    Check(view.MergeRecheckError is null || !view.MergeRecheckError.Contains("current target"),
                        "Verified terminal result retained the expired preview warning");
                    Check(view.MergeRecheckError is null, "Superseded restart error survived current terminal evidence");
                    Check(view.MergeRecheckRequestedAt == requestedAt, "Terminal cleanup lost request evidence");
                    await f.Service.RefreshAsync();
                    Check(f.Patches.Count == 2 && f.Service.Current.MergeCheckStatus!.Contains("0 with re-check/ref errors"),
                        "Terminal cleanup retained a false summary error or duplicated a retry");
                });

        await test("merge slow recovery includes transport failures for the same revisions", async () =>
        {
            using var f = new Fixture();
            var p = f.Add(); p.Preview = Fixture.New; f.ReturnQueued = false;
            await f.Service.RefreshAsync();
            f.Clock.Advance(TimeSpan.FromMinutes(10));
            f.PatchFailure = HttpStatusCode.ServiceUnavailable;
            await f.Service.RefreshAsync();
            f.PatchFailure = null;
            f.Clock.Advance(TimeSpan.FromHours(1));
            await f.Service.RefreshAsync();
            Check(f.Patches.Count == 3 && f.View(p).MergeRecheckError is null &&
                f.View(p).Gates["merge"].Label == "Waiting for ADO" && f.View(p).Lane == Lane.NeedsHuman,
                "Slow recovery failed or hid human work");
            f.Heads[p.Repo] = new string('c', 40);
            await f.Service.RefreshAsync();
            Check(f.Patches.Count == 3, "Target churn bypassed an unanswered accepted request's cooldown");
        });

        foreach (var manualRejected in new[] { false, true })
            await test($"manual merge re-check with unknown heads preserves slow recovery cadence, rejected={manualRejected}", async () =>
            {
                using var f = new Fixture();
                var p = f.Add(); p.Preview = Fixture.New; f.ReturnQueued = false;
                await f.Service.RefreshAsync();
                f.Clock.Advance(TimeSpan.FromMinutes(10));
                await f.Service.RefreshAsync();
                Check(f.Patches.Count == 2 && f.View(p).MergeRecheckRetryAt == f.Clock.GetUtcNow().AddMinutes(30), "Slow recovery was not scheduled");

                f.Clock.Advance(TimeSpan.FromMinutes(30));
                f.HeadFailure = HttpStatusCode.Forbidden;
                if (manualRejected) f.PatchFailure = HttpStatusCode.Forbidden;
                try
                {
                    var result = await f.Service.RestartMergeAsync(p.Key);
                    Check(!manualRejected && result.Requested, "Manual request was not accepted");
                }
                catch (InvalidOperationException ex) when (manualRejected)
                {
                    Check(ex.Message.Contains("403"), "Manual request failed for another reason");
                }
                Check(f.Patches.Count == 3 && f.View(p).MergeCheckError?.Contains("Cannot verify merge target") == true,
                    "Manual request did not exercise an unverified target");

                f.HeadFailure = null; f.PatchFailure = null;
                await f.Service.RefreshOneAsync(p.Key);
                Check(f.View(p).MergeRecheckRetryAt == f.Clock.GetUtcNow().AddMinutes(30), "Recovering the same heads erased slow recovery cadence");
                for (var i = 0; i < 2; i++)
                {
                    f.Clock.Advance(TimeSpan.FromMinutes(10));
                    await f.Service.RefreshAsync();
                    Check(f.Patches.Count == 3, "Unknown manual heads accelerated automatic attempts for unchanged revisions");
                }

                p.Source = Fixture.New;
                f.Clock.Advance(TimeSpan.FromMinutes(10));
                await f.Service.RefreshAsync();
                Check(f.Patches.Count == 4 && f.View(p).MergeRecheckRetryAt == f.Clock.GetUtcNow().AddMinutes(10), "A verified new source did not receive fast recovery");
                f.Clock.Advance(TimeSpan.FromMinutes(10));
                await f.Service.RefreshAsync();
                Check(f.Patches.Count == 5 && f.View(p).MergeRecheckRetryAt == f.Clock.GetUtcNow().AddMinutes(30), "New revisions did not enter slow recovery");
                f.Clock.Advance(TimeSpan.FromMinutes(10));
                await f.Service.RefreshAsync();
                Check(f.Patches.Count == 5, "New revision budget was exceeded");
            });

        foreach (var original in new[] { "succeeded", "conflicts" })
        foreach (var missingPreview in new[] { false, true })
            await test($"merge recurring recovery reads between requests and converges from {original}, missing={missingPreview}", async () =>
            {
                using var f = new Fixture { ReturnQueued = false };
                var p = f.Add();
                p.MergeStatus = original;
                p.Preview = missingPreview ? null : Fixture.New;
                await f.Service.RefreshAsync();
                Check(f.Patches.Count == 1 && f.Reads(p) == 3, "First restart did not preflight and read back immediately");
                for (var minute = 2; minute <= 70; minute += 2)
                {
                    var reads = f.Reads(p);
                    var patches = f.Patches.Count;
                    f.Clock.Advance(TimeSpan.FromMinutes(2));
                    await f.Service.RefreshAsync();
                    var expected = minute < 10 ? 1 : minute < 40 ? 2 : minute < 70 ? 3 : 4;
                    Check(f.Patches.Count == expected && f.Reads(p) - reads == (expected > patches ? 3 : 1),
                        $"At minute {minute}, lost periodic reads or immediate readback, or violated cooldown");
                    Check(f.View(p).Gates["merge"].Label == "Waiting for ADO" &&
                        !f.View(p).Gates["merge"].Detail!.Contains("earlier", StringComparison.OrdinalIgnoreCase),
                        "Unchanged ADO evidence produced confusing older-result prose");
                }
                f.ReturnQueued = true;
                f.Clock.Advance(TimeSpan.FromMinutes(30));
                await f.Service.RefreshAsync();
                Check(f.Patches.Count == 5 && f.View(p).Gates["merge"].Label == "Queued", "Slow retry did not consume actual queued evidence");
                for (var i = 0; i < 3; i++)
                {
                    var reads = f.Reads(p);
                    f.Clock.Advance(TimeSpan.FromMinutes(30));
                    await f.Service.RefreshAsync();
                    Check(f.Patches.Count == 5 && f.Reads(p) == reads + 1, "Queued evaluation was restarted or stopped being fetched");
                }
                f.Complete(p);
                p.MergeStatus = original == "succeeded" ? "conflicts" : "succeeded";
                await f.Service.RefreshAsync();
                Check(f.View(p).Gates["merge"].Label == (original == "succeeded" ? "Conflicts" : "Clean") &&
                    !f.View(p).MergeRecheckAwaitingEvidence && f.View(p).MergeRecheckError is null,
                    "Final exact-pair result did not converge in the opposite direction");
                f.Clock.Advance(TimeSpan.FromHours(2));
                await f.Service.RefreshAsync();
                Check(f.Patches.Count == 5, "Fresh result kept requesting recovery");
            });

        await test("failed preflights back off and cannot starve unwritten peers under the four-request cap", async () =>
        {
            using var f = new Fixture { ReturnQueued = false };
            var prs = Enumerable.Range(1, 9).Select(id => f.Add(id: id)).ToArray();
            foreach (var p in prs) p.Preview = Fixture.New;
            var preflight = false;
            var failures = new Dictionary<string, int>();
            f.Service.Changed += s => preflight = !s.Refreshing;
            f.BeforePrRead = (p, _) =>
            {
                if (preflight && (failures.ContainsKey(p.Key) || failures.Count < 4))
                {
                    failures[p.Key] = failures.GetValueOrDefault(p.Key) + 1;
                    f.FailPrs.Add(p.Key);
                }
                else f.FailPrs.Remove(p.Key);
            };
            await f.Service.RefreshAsync();
            Check(f.Patches.Count == 0, "Fixture did not exercise failed preflights");
            f.Clock.Advance(TimeSpan.FromMinutes(2));
            await f.Service.RefreshAsync();
            Check(f.Patches.Count == 4 && f.Patches.All(key => !failures.ContainsKey(key)), "Failed preflights starved first peers");
            f.Clock.Advance(TimeSpan.FromMinutes(2));
            await f.Service.RefreshAsync();
            Check(prs.Where(p => !failures.ContainsKey(p.Key)).All(p => f.Patches.Contains(p.Key)), "Unwritten last peer was starved by retries");
            var backedOff = prs.Where(p => failures.GetValueOrDefault(p.Key) >= 2).ToArray();
            Check(backedOff.Length == 3, "Fixture did not exercise repeated preflight failures");
            var reads = backedOff.Select(f.Reads).ToArray();
            f.BeforePrRead = null; f.FailPrs.Clear();
            f.Clock.Advance(TimeSpan.FromMinutes(2));
            await f.Service.RefreshAsync();
            Check(backedOff.Select((p, i) => f.Reads(p) == reads[i] + 1).All(x => x),
                "Repeated failed preflights bypassed slow retry backoff");
        });

        await test("merge forbidden writes back off repeatedly and current success supersedes the error", async () =>
        {
            using var f = new Fixture { PatchFailure = HttpStatusCode.Forbidden };
            var p = f.Add(); p.Preview = Fixture.New;
            await f.Service.RefreshAsync();
            for (var minute = 2; minute <= 64; minute += 2)
            {
                f.Clock.Advance(TimeSpan.FromMinutes(2));
                await f.Service.RefreshAsync();
                var expected = minute < 32 ? 2 : minute < 62 ? 3 : 4;
                Check(f.Patches.Count == expected && f.View(p).Gates["merge"].Label == "Check error" &&
                    f.View(p).MergeRecheckError!.Contains("403"), "403 was replayed early or lost its current error");
            }
            f.Complete(p);
            await f.Service.RefreshAsync();
            Check(f.Patches.Count == 4 && f.View(p).Gates["merge"].Label == "Clean" &&
                f.View(p).MergeRecheckError is null, "Current success retained a stale 403 or restarted");
        });

        await test("merge forced checks of current results stop after bounded failure recovery", async () =>
        {
            using var f = new Fixture { PatchFailure = HttpStatusCode.Forbidden };
            var p = f.Add();
            await f.Service.RefreshAsync(forceMergeCheck: true);
            f.Clock.Advance(TimeSpan.FromMinutes(2));
            await f.Service.RefreshAsync();
            Check(f.Patches.Count == 2, "Force error did not receive its initial retry");
            f.Clock.Advance(TimeSpan.FromHours(2));
            await f.Service.RefreshAsync();
            Check(f.Patches.Count == 2 && f.View(p).Gates["merge"].Label == "Clean" &&
                f.View(p).MergeRecheckError!.Contains("403"), "A failed fresh sweep became perpetual or hid its failure");
        });

        await test("target read failure cannot erase the baseline or hide later external target movement", async () =>
        {
            using var f = new Fixture();
            var a = f.Add(); f.Add("repo-two");
            await f.Service.RefreshAsync();
            f.HeadFailure = HttpStatusCode.Forbidden;
            await f.Service.RefreshAsync();
            Check(f.Patches.Count == 0, "Ref errors triggered a merge sweep");
            f.Heads["repo-one"] = Fixture.New;
            f.HeadFailure = null;
            await f.Service.RefreshAsync();
            Check(f.Patches.SequenceEqual([a.Key]), "Recovered target did not recheck only its older preview");
        });

        await test("manual and scheduled restarts serialize and never duplicate an outstanding preview", async () =>
        {
            using var f = new Fixture();
            var p = f.Add();
            await f.Service.RefreshAsync();
            f.HoldPatch = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var sweep = f.Service.RefreshAsync(forceMergeCheck: true);
            await f.PatchEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var manual = f.Service.RestartMergeAsync(p.Key);
            f.HoldPatch.SetResult();
            await sweep;
            var result = await manual;
            Check(f.Patches.SequenceEqual([p.Key]) && !result.Requested, "Manual action duplicated scheduled restart");
        });

        await test("successful manual merge re-check consumes an outstanding force sweep after a current read-back", async () =>
        {
            using var f = new Fixture();
            var prs = Enumerable.Range(1, 5).Select(id => f.Add(id: id)).ToArray();
            await f.Service.RefreshAsync(forceMergeCheck: true);
            Check(f.Patches.Count == 4, "Fixture did not leave one forced re-check deferred");
            var deferred = prs.Single(p => !f.Patches.Contains(p.Key));
            deferred.Preview = Fixture.New;
            f.BeforePrRead = (pr, n) => { if (pr == deferred && n == 4) f.Complete(pr); };

            var result = await f.Service.RestartMergeAsync(deferred.Key);
            Check(result.Requested && f.Patches.Count == 5 && f.View(deferred).Gates["merge"].Label == "Clean" &&
                !f.View(deferred).MergeRecheckAwaitingEvidence, "Manual re-check did not observe a current result");

            f.Clock.Advance(TimeSpan.FromMinutes(10));
            await f.Service.RefreshAsync();
            Check(f.Patches.Count == 5, "Automatic refresh replayed the deferred sweep after a successful manual re-check");
        });

        await test("only explicit refresh marks snapshots for a reorder; row updates and merge sweeps do not", async () =>
        {
            using var f = new Fixture();
            var p = f.Add();
            await f.Service.RefreshAsync();
            await f.Service.RefreshOneAsync(p.Key);
            await f.Service.RefreshAsync(forceMergeCheck: true);
            Check(f.Service.Current.OrderRevision == 0, "Automatic refresh/merge sweep reordered the UI");
            f.Complete(p);
            await f.Service.RefreshAsync(reorder: true);
            Check(f.Service.Current.OrderRevision == 1, "Explicit refresh did not authorize a reorder");
            await f.Service.RefreshOneAsync(p.Key);
            await f.Service.RefreshAsync();
            Check(f.Service.Current.OrderRevision == 1, "Background/single-row updates changed the reorder revision");
        });

        await test("several target advances during an in-flight job coalesce into one deferred sweep at the latest head", async () =>
        {
            using var f = new Fixture();
            var p = f.Add();
            await f.Service.RefreshAsync();
            f.Heads[p.Repo] = Fixture.New;
            await f.Service.RefreshAsync();
            var earlier = new string('c', 40);
            f.Heads[p.Repo] = earlier;
            await f.Service.RefreshAsync();
            f.Heads[p.Repo] = new string('d', 40);
            await f.Service.RefreshAsync();
            Check(f.Patches.Count == 1, "Target burst cancelled an in-flight preview");
            p.MergeStatus = "succeeded"; p.Preview = earlier;
            await f.Service.RefreshAsync();
            Check(f.Patches.Count == 2, "Deferred latest-head sweep missing");
            f.Complete(p);
            await f.Service.RefreshAsync();
            Check(f.Patches.Count == 2 && !f.View(p).MergeRecheckPending, "Burst caused repeated sweep generations on unchanged refs");
        });

        await test("fresh recomputed conflicts replace pending state and report the actual blocked result", async () =>
        {
            using var f = new Fixture();
            var p = f.Add(); p.Preview = Fixture.New;
            await f.Service.RefreshAsync();
            f.Complete(p); p.MergeStatus = "conflicts";
            await f.Service.RefreshAsync();
            Check(!f.View(p).MergeRecheckPending && f.View(p).Lane == Lane.Blocked &&
                f.View(p).Gates["merge"].Label == "Conflicts", "Recomputed conflicts hidden by optimistic pending/clean state");
            await f.Service.RefreshOneAsync(p.Key);
            Check(f.View(p).Blockers.Count(x => x.Contains("Merge conflicts")) == 1, "Reclassification duplicated blockers");
        });

        await test("all PRs: a fresh install lists other authors' PRs, marks watched authors and auto-rechecks only mine and watched", async () =>
        {
            using var f = new Fixture();
            var mine = f.Add(); var stranger = f.Add(id: 2); stranger.Author = "stranger";
            await f.Service.RefreshAsync();
            Check(f.Service.Current.Prs.Count == 2 && !f.View(stranger).IsMine && !f.View(stranger).IsWatched, "Fresh install hid another author's PR");
            f.Store.Current.Whitelist.Add("Friend");
            var friend = f.Add(id: 3); friend.Author = "Friend";
            await f.Service.RefreshAsync();
            Check(f.View(friend).IsWatched && !f.View(mine).IsWatched && !f.View(stranger).IsWatched, "Watched flag wrong");
            f.Heads["repo-one"] = Fixture.New;
            await f.Service.RefreshAsync();
            Check(f.Patches.Order().SequenceEqual(new[] { mine.Key, friend.Key }.Order()), "Automatic re-check scope wrong: " + string.Join(",", f.Patches));
            Check((await f.Service.RestartMergeAsync(stranger.Key)).Requested && f.Patches.Contains(stranger.Key), "Explicit re-check of another author's PR was refused");
        });

        await test("unwatching an author during the automatic preflight read stops its re-check", async () =>
        {
            using var f = new Fixture();
            f.Store.Current.Whitelist.Add("Friend");
            var mine = f.Add(); mine.Preview = Fixture.New;
            var friend = f.Add(id: 2); friend.Author = "Friend"; friend.Preview = Fixture.New;
            f.BeforePrRead = (pr, n) => { if (pr.Key == friend.Key && n == 2) f.Store.Current.Whitelist.Clear(); };
            await f.Service.RefreshAsync();
            Check(f.Patches.SequenceEqual([mine.Key]), "Unwatched author's PR was re-checked automatically: " + string.Join(",", f.Patches));
            Check(f.View(friend).Gates["merge"].Detail?.Contains("Re-check merge") == true, "Unwatched stale PR promised an automatic re-check: " + f.View(friend).Gates["merge"].Detail);
            f.Store.Current.Whitelist.Add("Friend");
            f.Service.ApplyMonitoringSettings();
            Check(f.View(friend).IsWatched && f.View(friend).Gates["merge"].Label == "Retry scheduled", "Re-watching did not refresh merge guidance: " + f.View(friend).Gates["merge"].Detail);
        });

        await test("unwatching an author while the automatic re-check send is blocked stops its PATCH", async () =>
        {
            using var f = new Fixture();
            f.Store.Current.Whitelist.Add("Friend");
            var friend = f.Add(); friend.Author = "Friend"; friend.Preview = Fixture.New;
            var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // Arm at the last preflight ref response, so the PATCH's token acquisition is held.
            f.BeforeSourceHead = (_, n) => { if (n == 2) f.BeforeToken = () => { blocked.TrySetResult(); return release.Task; }; };
            var refresh = f.Service.RefreshAsync();
            await blocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
            f.Store.Current.Whitelist.Clear();
            release.SetResult();
            await refresh;
            var view = f.View(friend);
            Check(f.Patches.Count == 0, "Blocked automatic re-check was sent after the author was unwatched");
            Check(view.MergeRecheckError is null && view.MergeCheckError is null && view.MergeRecheckRequestedAt is null && !view.MergeRecheckPending,
                "Skipped send was recorded as an error or request: " + view.MergeRecheckError);
        });

        await test("a failed manual re-check of an unwatched conflicted PR points to Re-check merge", async () =>
        {
            using var f = new Fixture();
            var stranger = f.Add(); stranger.Author = "stranger"; stranger.MergeStatus = "conflicts";
            await f.Service.RefreshAsync();
            f.PatchFailure = HttpStatusCode.ServiceUnavailable;
            var error = "";
            try { await f.Service.RestartMergeAsync(stranger.Key); } catch (InvalidOperationException ex) { error = ex.Message; }
            Check(error.EndsWith(" Use Re-check merge to retry.") && f.View(stranger).MergeRecheckError?.EndsWith(" Use Re-check merge to retry.") == true,
                "Wrong retry guidance: " + error + " | " + f.View(stranger).MergeRecheckError);
            f.Store.Current.Whitelist.Add("stranger");
            f.Service.ApplyMonitoringSettings();
            Check(f.View(stranger).Gates["merge"].Detail?.Contains("paused without a verified eligible preview.") == true, "Watching did not refresh the merge tooltip: " + f.View(stranger).Gates["merge"].Detail);
        });

        await test("merge order bridge snapshot matches the browser contract", async () =>
        {
            using var f = new Fixture();
            const string repoId = "00000000-0000-0000-0000-000000000002";
            var refreshed = new DateTimeOffset(2026, 1, 2, 12, 0, 0, TimeSpan.Zero);
            PrView Member(int id, string head) => new()
            {
                Key = $"{repoId}:{id}", Id = id, Title = $"Synthetic change {id}", Url = $"https://example.invalid/pr/{id}",
                Org = "Example", Project = "Demo", ProjectId = "00000000-0000-0000-0000-000000000001",
                Repo = "Shared Name", RepoId = repoId, Author = new("Fixture", null, null),
                Created = refreshed.AddDays(-1), Updated = refreshed.AddMinutes(-id),
                Lane = Lane.NeedsHuman, HumanActions = { "reviews" }, MergeStatus = "succeeded",
                SourceBranch = $"change-{id}", TargetBranch = "trunk", TargetRef = "refs/heads/trunk",
                CurrentSourceCommit = head, MergeOrderSourceCommit = head, MergeOrderIteration = 2,
                CurrentTargetCommit = new string('a', 40), CurrentTargetRead = 3, MergeStrategy = "squash",
            };
            var snapshot = new Snapshot
            {
                Revision = 7, OrderRevision = 4, LastRefresh = refreshed,
                Prs = [Member(1, new string('b', 40)), Member(2, new string('c', 40))],
                DefaultBranches = new() { [RepoRef.KeyFor("Example", "Demo", "Shared Name")] = "refs/heads/trunk" },
            };
            string[] keys = [$"{repoId}:1", $"{repoId}:2"];
            var request = new MergeOrderRequest(new Guid("00000000-0000-0000-0000-000000000003"), "needsHuman", "all", "", "", keys);
            var selection = PrService.SelectMergeOrder(snapshot, f.Store.Current, request).Selection;
            Check(selection.Members.Select(m => m.Key).SequenceEqual(keys), "Unexpected native merge-order candidates");

            string? message = null;
            var bridge = new Bridge(f.Service, f.Store, json => { message = json; return Task.CompletedTask; }, _ => { });
            await bridge.PushSnapshotAsync(snapshot);
            var actual = JsonNode.Parse(message!);
            var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "merge-order-snapshot.json");
            if (!JsonNode.DeepEquals(JsonNode.Parse(File.ReadAllText(path)), actual))
                throw new Exception("Merge order snapshot contract changed. Actual envelope:\n" +
                    actual!.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        });

        await test("merge order snapshot sends the observed source head, including when a re-check sees a new head", async () =>
        {
            using var f = new Fixture();
            var pr = f.Add();
            string? message = null;
            var bridge = new Bridge(f.Service, f.Store, json => { message = json; return Task.CompletedTask; }, _ => { });
            await f.Service.RefreshAsync();
            await bridge.PushSnapshotAsync(f.Service.Current);
            var initial = JsonNode.Parse(message!)?["data"]?["prs"]?[0];
            Check(initial?["isFork"]?.GetValue<bool>() == false, "A same-repository source was identified as a fork");
            Check(initial?["currentSourceCommit"]?.GetValue<string>() == Fixture.Old,
                "The dashboard did not receive the initial live head");
            pr.Source = Fixture.New;
            await f.Service.RestartMergeAsync(pr.Key);
            await bridge.PushSnapshotAsync(f.Service.Current);
            Check(JsonNode.Parse(message!)?["data"]?["prs"]?[0]?["currentSourceCommit"]?.GetValue<string>() == Fixture.New,
                "The dashboard did not receive the updated live head from the re-check");
        });

        await test("merge order target read provenance follows successful ref reads, not snapshot updates", async () =>
        {
            using var f = new Fixture();
            var first = f.Add();
            var second = f.Add(id: 2);
            await f.Service.RefreshAsync();
            var initial = f.View(first).CurrentTargetRead;
            Check(initial is > 0 && f.View(second).CurrentTargetRead == initial, "Shared target ref read did not share provenance");
            f.Service.ApplyMonitoringSettings();
            Check(f.View(first).CurrentTargetRead == initial, "Republishing a snapshot invented a target read");

            await f.Service.RefreshOneAsync(second.Key);
            var reread = f.View(second).CurrentTargetRead;
            Check(reread > initial && f.View(second).CurrentTargetCommit == Fixture.Old &&
                f.View(first).CurrentTargetRead == initial, "A same-commit single-PR read was not distinguished from cached heads");
            f.HeadFailure = HttpStatusCode.Forbidden;
            await f.Service.RefreshOneAsync(second.Key);
            Check(f.View(second).CurrentTargetCommit is null && f.View(second).CurrentTargetRead is null,
                "A failed ref read retained target evidence");

            f.HeadFailure = null;
            await f.Service.RestartMergeAsync(second.Key);
            string? message = null;
            var bridge = new Bridge(f.Service, f.Store, json => { message = json; return Task.CompletedTask; }, _ => { });
            await bridge.PushSnapshotAsync(f.Service.Current);
            var row = JsonNode.Parse(message!)!["data"]!["prs"]!.AsArray().Single(p => p!["id"]!.GetValue<int>() == second.Id)!;
            Check(row["currentTargetRead"]!.GetValue<long>() > reread &&
                row["currentTargetCommit"]!.GetValue<string>() == Fixture.Old,
                "The dashboard did not receive new provenance for the recovered same-commit re-check");
        });

        await test("merge order dashboard refresh failures persist until a full refresh completes", async () =>
        {
            using var f = new Fixture();
            var pr = f.Add();
            await f.Service.RefreshAsync();
            f.Clock.FailNextRead = true;
            await f.Service.RefreshAsync();
            var error = f.Service.Current.Error;
            Check(error == "Fixture clock unavailable.", "Fixture did not fail the dashboard refresh");
            await f.Service.RefreshOneAsync(pr.Key);
            Check(f.Service.Current.Error == error, "One PR refresh cleared the dashboard failure");
            var snapshots = new List<Snapshot>();
            f.Service.Changed += snapshots.Add;
            await f.Service.RefreshAsync();
            Check(snapshots[0].Refreshing && snapshots[0].Error == error && f.Service.Current.Error is null,
                "The retry cleared the failure before full refresh evidence arrived, or never cleared it");
        });

        await test("merge order distinguishes a failed active list from an empty repository", async () =>
        {
            using var f = new Fixture();
            f.Add(); f.Add("repo-two");
            f.FailLists.Add("repo-two");
            await f.Service.RefreshAsync();
            Check(f.Service.Current.IncompleteActiveRepos is ["offline/project/repo-two"], "Missing or unscoped list failure");
            f.FailLists.Clear();
            await f.Service.RefreshAsync();
            Check(f.Service.Current.IncompleteActiveRepos is null, "Recovered active list is still marked incomplete");
        });

        await test("active list: a full 1000-PR page warns that some PRs may be missing", async () =>
        {
            using var f = new Fixture();
            f.Store.Current.IgnoreDrafts = true;
            for (var id = 1; id <= 1000; id++) f.Add(id: id).Draft = true;
            await f.Service.RefreshAsync();
            Check(f.Service.Current.IncompleteActiveRepos is ["offline/project/repo-one"], "Capped list looked complete");
            Check(f.Service.Current.RepoErrors.SequenceEqual(new[] { "repo-one: Showing the first 1000 active PRs; some PRs may be missing." }),
                "Active cap did not warn: " + string.Join("|", f.Service.Current.RepoErrors));
        });

        await test("completed history: default checks at most 100 per repository before filtering and warns only on a full page", async () =>
        {
            using var f = new Fixture();
            var active = f.Add();
            f.CompletedNoise = 100;
            await f.Service.RefreshAsync();
            var s = f.Service.Current;
            Check(s.Completed.Count == 100 && s.CompletedWarnings.SequenceEqual(
                [new("offline", "project", active.Repo, "Checked 100 completions in this repository; some PRs may be missing.")]),
                "Default cap did not report possible truncation: " + string.Join("|", s.CompletedWarnings));
            Check(f.CompletedQueries.Single().Contains("&$top=100&$skip=0&"), "Default cap requested more than one bounded page");
            Check(s.Prs.Single().Key == active.Key && s.Error is null && s.RepoErrors.Count == 0, "History cap affected active refresh");

            f.CompletedNoise = 99;
            await f.Service.RefreshAsync();
            Check(f.Service.Current.Completed.Count == 99 && f.Service.Current.CompletedWarnings.Count == 0, "A short page did not report an exact result");
        });

        await test("completed history: a larger cap requests only the remaining rows independently per repository", async () =>
        {
            using var f = new Fixture();
            var first = f.Add();
            var second = f.Add(repo: "repo-two");
            f.Store.Current.CompletedHistoryLimit = PrService.CompletedPageSize + 7;
            f.CompletedNoise = PrService.CompletedPageSize + 9;
            await f.Service.RefreshAsync();
            var s = f.Service.Current;
            Check(f.CompletedQueries.Count == 4 &&
                f.CompletedQueries.Count(q => q.Contains($"&$top={PrService.CompletedPageSize}&$skip=0&")) == 2 &&
                f.CompletedQueries.Count(q => q.Contains($"&$top=7&$skip={PrService.CompletedPageSize}&")) == 2,
                "History did not request the remaining budget per repository: " + string.Join("|", f.CompletedQueries));
            Check(s.Completed.GroupBy(c => c.Repo).Select(group => group.Count()).SequenceEqual([1007, 1007]) &&
                s.CompletedWarnings.SequenceEqual(new[] { first.Repo, second.Repo }.Select(r =>
                    new CompletedHistoryWarning("offline", "project", r, "Checked 1007 completions in this repository; some PRs may be missing."))),
                "Bounded history did not stop and warn at the configured cap for both repositories");
        });

        foreach (var extra in new[] { 0, 7 })
            await test($"completed history: unlimited mode counts a full page followed by {extra} more results without truncation", async () =>
            {
                using var f = new Fixture();
                var active = f.Add();
                var old = f.Add(id: 2);
                old.Status = "completed";
                old.Closed = "2026-10-20T00:00:00Z";
                f.Store.Current.CompletedHistoryLimit = 0;
                f.CompletedNoise = PrService.CompletedPageSize + extra - 1;
                await f.Service.RefreshAsync();
                var s = f.Service.Current;
                Check(s.Completed.Count == f.CompletedNoise && s.CompletedWarnings.Count == 0,
                    "History was truncated or warned on a successful paginated read");
                Check(f.CompletedQueries.Count == 2 &&
                    f.CompletedQueries.All(q => q.Contains("searchCriteria.queryTimeRangeType=closed") &&
                        q.Contains("searchCriteria.minTime=2026-10-25T00:00:00Z")) &&
                    f.CompletedQueries[1].Contains($"$skip={PrService.CompletedPageSize}"),
                    "History did not advance by the unfiltered page size: " + string.Join("|", f.CompletedQueries));
                Check(s.Prs.Single().Key == active.Key && s.Error is null && s.RepoErrors.Count == 0, "History affected active refresh");
            });

        foreach (var (body, status, reason) in new[] {
            ("""{"message":"list denied"}""", HttpStatusCode.Forbidden, "list denied"),
            ("""{"value":[{"pullRequestId":9000}]}""", HttpStatusCode.OK, "did not advance")
        })
            await test($"completed history: a follow-up page reporting '{reason}' keeps the first page and warns", async () =>
            {
                using var f = new Fixture();
                var active = f.Add();
                f.CompletedNoise = PrService.CompletedPageSize;
                f.Store.Current.CompletedHistoryLimit = 0;
                f.CompletedResponse = (body, status);
                f.CompletedResponseStart = PrService.CompletedPageSize;
                await f.Service.RefreshAsync();
                var s = f.Service.Current;
                var warning = s.CompletedWarnings.Single();
                Check(f.CompletedQueries.Count == 2 && s.Completed.Count == PrService.CompletedPageSize &&
                    warning is { Org: "offline", Project: "project", Repo: "repo-one" } &&
                    warning.Message.StartsWith("Completed history incomplete:") && warning.Message.Contains(reason),
                    "History lost its first page, did not stop, or did not warn");
                Check(s.Prs.Single().Key == active.Key && s.Error is null && s.RepoErrors.Count == 0, "History affected active refresh");
            });

        await test("completed history: in-window completions by any author sort by closed date; abandoned and old never appear", async () =>
        {
            using var f = new Fixture();
            f.Store.Current.Whitelist.Add("Friend");
            PullRequest Done(int id, string closed, string author = "me", string status = "completed")
            {
                var p = f.Add(id: id); p.Status = status; p.Closed = closed; p.Author = author; return p;
            }
            var old = Done(2, "2026-10-20T00:00:00Z");
            var newest = Done(3, "2026-10-31T12:00:00Z");
            var hidden = Done(4, "2026-10-27T00:00:00Z");
            var abandoned = Done(5, "2026-10-30T00:00:00Z", status: "abandoned");
            var stranger = Done(6, "2026-10-30T00:00:00Z", author: "stranger");
            var friend = Done(7, "2026-10-29T00:00:00Z", author: "Friend");
            f.Store.Current.Hidden.Add(hidden.Key);
            await f.Service.RefreshAsync();
            var c = f.Service.Current.Completed;
            Check(c.Select(x => x.Key).SequenceEqual(new[] { newest.Key, stranger.Key, friend.Key, hidden.Key }), "Wrong history rows/order: " + string.Join(",", c.Select(x => x.Key)));
            Check(c[0].IsMine && !c[1].IsMine && !c[1].IsWatched && c[2].IsWatched && !c[0].IsWatched && c[3].IsHidden && !c[0].IsHidden && c.All(x => x.ClosedBy is null),
                "History lost mine/watched/hidden or invented closedBy");
            Check(f.Service.Current.Prs.Count == 0, "History entered active PRs");
            try { f.Service.Find(newest.Key); throw new Exception("Completed PR became actionable"); }
            catch (InvalidOperationException) { }
        });

        await test("completed history: obtained completed detail moves a PR exactly once; disappearance and abandonment never do", async () =>
        {
            using var f = new Fixture();
            var p = f.Add(); var gone = f.Add(id: 2); var abandoned = f.Add(id: 3); var during = f.Add(id: 4);
            await f.Service.RefreshAsync();
            p.Status = "completed"; p.Closed = "2026-10-31T00:00:00Z";
            await f.Service.RefreshOneAsync(p.Key);
            var s = f.Service.Current;
            Check(s.Prs.All(x => x.Key != p.Key) && s.Completed.Single().Key == p.Key, "Detail completion did not move into history");
            Check(!System.Text.Json.JsonSerializer.Serialize(s.Prs[0]).Contains("CompletedAt"), "Internal completion evidence changed the PR wire type");
            abandoned.Status = "abandoned"; abandoned.Closed = "2026-10-31T00:00:00Z";
            await f.Service.RefreshOneAsync(abandoned.Key);
            Check(f.Service.Current.Completed.Single().Key == p.Key && f.Service.Current.Prs.All(x => x.Key != abandoned.Key), "Abandoned PR entered history");
            gone.Status = "completed"; // No dated completion evidence: it only disappears.
            f.BeforePrRead = (pr, _) => { if (pr == during) { during.Status = "completed"; during.Closed = "2026-10-31T06:00:00Z"; } };
            var snaps = new List<Snapshot>();
            f.Service.Changed += snaps.Add;
            await f.Service.RefreshAsync();
            Check(snaps[0].Refreshing && snaps[0].Completed.Single().Key == p.Key, "Refreshing snapshot dropped history");
            var keys = f.Service.Current.Completed.Select(x => x.Key).ToList();
            Check(keys.SequenceEqual(new[] { during.Key, p.Key }), "History duplicated, missed a detail move, or inferred completion: " + string.Join(",", keys));
            Check(f.Service.Current.Prs.All(x => x.Key != during.Key && x.Key != gone.Key), "Completed PR stayed active");
        });

        foreach (var (body, status) in new[] { ("""{"message":"denied"}""", HttpStatusCode.Forbidden), ("{}", HttpStatusCode.OK), ("", HttpStatusCode.OK), ("""{"value":{}}""", HttpStatusCode.OK) })
            await test("completed history unavailable (" + status + " " + body + ") warns without harming active PRs", async () =>
            {
                using var f = new Fixture();
                var p = f.Add();
                f.CompletedResponse = (body, status);
                await f.Service.RefreshAsync();
                var s = f.Service.Current;
                Check(s.Error is null && s.RepoErrors.Count == 0 && s.Prs.Single().Key == p.Key && s.Prs[0].Error is null, "History failure harmed active results");
                var warning = s.CompletedWarnings.Single();
                Check(s.Completed.Count == 0 && warning is { Org: "offline", Project: "project", Repo: "repo-one" } &&
                    warning.Message.StartsWith("Completed history unavailable:"), "History failure was hidden as an empty success or missing repository identity");
            });

        await test("completed history: dated terminal detail wins even when active-only enrichment fails or the PR is an ignored draft", async () =>
        {
            using var f = new Fixture();
            f.Store.Current.IgnoreDrafts = true;
            var p = f.Add(); var draft = f.Add(id: 2); draft.Draft = true; var live = f.Add(id: 3);
            f.CompletedResponse = ("""{"value":[]}""", HttpStatusCode.OK);
            f.FailEnrichment = true;
            // Listed as active, then the detail read sees a dated completion.
            f.BeforePrRead = (pr, _) => { if (pr == p) { pr.Status = "completed"; pr.Closed = "2026-10-31T00:00:00Z"; } };
            await f.Service.RefreshAsync();
            var s = f.Service.Current;
            Check(s.Completed.Single().Key == p.Key && s.Prs.All(x => x.Key != p.Key) && s.Prs.Any(x => x.Key == live.Key),
                "Terminal detail fell back to an active row: " + string.Join(",", s.Prs.Select(x => x.Key)));
            Check(f.View(live).Error is not null, "Fixture did not fail active enrichment");
            try { f.Service.Find(p.Key); throw new Exception("Completed PR stayed actionable"); } catch (InvalidOperationException) { }
            f.BeforePrRead = null;
            live.Status = "completed"; live.Closed = "2026-10-31T01:00:00Z";
            await f.Service.RefreshOneAsync(live.Key);
            draft.Status = "completed"; draft.Closed = "2026-10-31T02:00:00Z";
            await f.Service.RefreshOneAsync(draft.Key);
            var keys = f.Service.Current.Completed.Select(x => x.Key).ToList();
            Check(keys.SequenceEqual(new[] { draft.Key, live.Key, p.Key }) && f.Service.Current.Prs.Count == 0,
                "Single refresh enrichment failure or ignored draft blocked the move: " + string.Join(",", keys));
        });

        await test("completed history: detail after unwatching stays as an unwatched row; a removed repository never enters history", async () =>
        {
            using var f = new Fixture();
            f.Store.Current.Whitelist.Add("Friend");
            var p = f.Add(); var friend = f.Add(id: 2); friend.Author = "Friend";
            f.CompletedResponse = ("""{"value":[]}""", HttpStatusCode.OK);
            await f.Service.RefreshAsync();
            var target = PopTarget.FromPr(f.View(p));
            f.Store.Current.Whitelist.Clear();
            friend.Status = "completed"; friend.Closed = "2026-10-31T00:00:00Z";
            await f.Service.RefreshOneAsync(friend.Key);
            Check(f.Service.Current.Completed.Single() is { IsWatched: false } row && row.Key == friend.Key, "Unwatched author's completion was dropped or still watched");
            f.Store.Current.Repos.Clear();
            p.Status = "completed"; p.Closed = "2026-10-31T00:00:00Z";
            var result = await f.Service.RefreshPopAsync(target);
            Check(result is not null && f.Service.Current.Completed.All(c => c.Key != p.Key), "Removed repository was reinserted into history");
        });

        await test("completed history: list completions use the settings current at publication, not refresh start", async () =>
        {
            foreach (var removeRepo in new[] { false, true })
            {
                using var f = new Fixture();
                f.Store.Current.Whitelist.Add("Friend");
                var listed = f.Add(); listed.Author = "Friend"; listed.Status = "completed"; listed.Closed = "2026-10-31T00:00:00Z";
                f.BeforeCompletedList = () => { if (removeRepo) f.Store.Current.Repos.Clear(); else f.Store.Current.Whitelist.Clear(); };
                await f.Service.RefreshAsync();
                var c = f.Service.Current.Completed;
                Check(removeRepo ? c.Count == 0 : c.Single() is { IsWatched: false }, removeRepo ? "Removed repository still published list-derived history" : "Removed watched author was dropped or still watched");
            }
        });

        await test("completed history: a listed dated completion beats a failed active detail but never an obtained active detail, even one whose enrichment failed", async () =>
        {
            using var f = new Fixture();
            var failed = f.Add(); var live = f.Add(id: 2);
            f.FailPrs.Add(failed.Key);
            // The obtained active detail's enrichment also fails, so it carries an Error without being a failed detail read.
            f.FailEnrichment = true;
            // The list saw both complete while the active reads still saw them active.
            var closed = new[] { failed, live }.Select(p => { var c = new PullRequest(p.Repo, p.Id) { Status = "completed", Closed = "2026-10-31T00:00:00Z" }; return c.Json(); }).ToArray();
            f.CompletedResponse = (new JsonObject { ["value"] = new JsonArray(closed) }.ToJsonString(), HttpStatusCode.OK);
            await f.Service.RefreshAsync();
            var s = f.Service.Current;
            Check(s.Prs.Select(x => x.Key).SequenceEqual(new[] { live.Key }) && s.Prs[0].Error is not null && s.Completed.Select(x => x.Key).SequenceEqual(new[] { failed.Key }),
                "Active=" + string.Join(",", s.Prs.Select(x => x.Key)) + " Completed=" + string.Join(",", s.Completed.Select(x => x.Key)));
        });

        await test("completed history: completions closed during a refresh are kept against the projection-time clock; later dates are not", async () =>
        {
            using var f = new Fixture();
            var a = f.Add(); var b = f.Add(id: 2);
            var listed = f.Add(id: 3); listed.Status = "completed"; listed.Closed = "2026-11-01T00:30:00Z";
            var future = f.Add(id: 4); future.Status = "completed"; future.Closed = "2026-11-01T05:00:00Z";
            f.BeforeCompletedList = () => f.Clock.Advance(TimeSpan.FromHours(1));
            f.BeforePrRead = (pr, _) =>
            {
                if (pr == a) { f.Clock.Advance(TimeSpan.FromHours(1)); a.Status = "completed"; a.Closed = "2026-11-01T01:30:00Z"; }
                if (pr == b) { b.Status = "completed"; b.Closed = "2026-11-01T05:00:00Z"; }
            };
            await f.Service.RefreshAsync();
            var s = f.Service.Current;
            var keys = s.Completed.Select(x => x.Key).ToList();
            Check(keys.Count(k => k == a.Key) == 1 && keys.Count(k => k == listed.Key) == 1 && !keys.Contains(future.Key) && !keys.Contains(b.Key),
                "Projection used a stale or missing upper bound: " + string.Join(",", keys));
            Check(s.Prs.All(x => x.Key != a.Key && x.Key != b.Key), "A terminal detail stayed active");
        });

        await test("completed history: wire cutoff is invariant under a non-Gregorian culture and future closed dates are rejected", async () =>
        {
            var culture = System.Globalization.CultureInfo.CurrentCulture;
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("th-TH");
            try
            {
                using var f = new Fixture();
                var listed = f.Add(); listed.Status = "completed"; listed.Closed = "2026-10-31T00:00:00Z";
                var future = f.Add(id: 2); future.Status = "completed"; future.Closed = "2026-11-02T00:00:00Z";
                var detail = f.Add(id: 3);
                await f.Service.RefreshAsync();
                Check(f.CompletedQueries.Single().Contains("searchCriteria.minTime=2026-10-25T00:00:00Z"), "Culture changed the wire cutoff: " + f.CompletedQueries.Single());
                Check(f.Service.Current.Completed.Single().Key == listed.Key, "Culture parse or future date changed history: " + string.Join(",", f.Service.Current.Completed.Select(x => x.Key)));
                detail.Status = "completed"; detail.Closed = "2026-11-03T00:00:00Z";
                await f.Service.RefreshOneAsync(detail.Key);
                Check(f.Service.Current.Completed.Single().Key == listed.Key, "Future-dated detail entered history");
            }
            finally { System.Globalization.CultureInfo.CurrentCulture = culture; }
        });
    }

    const string GitRepo = "git-fixture";
    const string GitRepoId = "12345678-0000-4000-8000-123456789abc";
    const string GitProjectId = "23456789-0000-4000-8000-123456789abc";
    static string RepoId(string repo) => repo == GitRepo ? GitRepoId : repo + "-id";
    static string ProjectId(string repo) => repo == GitRepo ? GitProjectId : "project-id";

    static async Task LocalMergeAsync()
    {
        var root = Directory.CreateTempSubdirectory("ado-dashboard-test-").FullName;
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var ct = limit.Token;
        var source = new MergeOrderGit(root);
        async Task<string> Git(params string[] args)
        {
            var result = await source.RunAsync(args, ct);
            Check(result.ExitCode == 0, $"{args[0]}: {result.Error}");
            return result.Text;
        }
        async Task<string> Commit(string file, string value)
        {
            File.WriteAllText(Path.Combine(root, file), value);
            await Git("add", file);
            await Git("commit", "-m", value);
            return await Git("rev-parse", "HEAD");
        }
        string? cache = null;
        var fetches = 0;
        try
        {
            await Git("init", "--template=", "--initial-branch=main", "--object-format=sha1");
            var baseline = await Commit("shared", "base");
            var main = await Commit("shared", "target");
            await Git("checkout", "-b", "topic", baseline);
            var conflict = await Commit("shared", "source");
            await Git("checkout", "-b", "independent", baseline);
            var clean = await Commit("other", "independent");
            using var f = new Fixture(async (info, token) =>
            {
                // Replace just the checked HTTPS transport. Exercise production refspecs and verification.
                var url = info.ArgumentList.IndexOf("--") + 1;
                Check(info.ArgumentList[url] == $"https://dev.azure.com/offline/project/_git/{GitRepo}" &&
                    info.Environment["GIT_ALLOW_PROTOCOL"] == "https", "Unverified remote");
                if (++fetches == 1)
                {
                    cache = info.WorkingDirectory;
                    Check(info.ArgumentList.Count - url == 4, "Expected three distinct pins in one fetch");
                }
                else Check(info.WorkingDirectory == cache && Directory.Exists(Path.Combine(cache, "refs", "adoprview")),
                    "Changed tips lost the previous bare repository and its negotiation refs");
                info.ArgumentList[url] = root;
                info.Environment["GIT_CONFIG_COUNT"] = "0";
                info.Environment["GIT_ALLOW_PROTOCOL"] = "file";
                return await MergeOrderProcess.RunAsync(info, token);
            });
            await using var service = f.Service;
            var mine = f.Add(GitRepo); mine.Source = mine.SourcePreview = conflict; mine.Preview = baseline;
            var watched = f.Add(GitRepo, 2); watched.Source = watched.SourcePreview = clean;
            watched.Preview = baseline; watched.MergeStatus = "conflicts"; watched.Author = "friend";
            f.Store.Current.Whitelist.Add("friend");
            var other = f.Add(GitRepo, 3); other.Author = "other"; other.Target = "topic-1";
            var duplicate = f.Add(GitRepo, 4); duplicate.Source = conflict;
            var hidden = f.Add(GitRepo, 5); f.Store.Current.Hidden.Add(hidden.Key);
            var draft = f.Add(GitRepo, 6); draft.Draft = true; f.Store.Current.IgnoreDrafts = true;
            f.Heads[GitRepo] = main;
            async Task Refresh()
            {
                await service.RefreshAsync();
                await service.LocalChecks.WaitAsync(ct);
                Check(service.Current.Error is null, service.Current.Error ?? "");
            }
            await Refresh();
            var blocked = f.View(mine);
            Check(blocked.Lane == Lane.Blocked && blocked.Gates["merge"].Label == "Local conflict" &&
                blocked.Blockers.Single().Contains("Local Git") && blocked.MergeStatus == "succeeded" &&
                blocked.LastMergeTargetCommit == baseline && !blocked.MergeRecheckPending && blocked.MergeRecheckRequestedAt is null,
                "Stale ADO success masked a real conflict or Git invented ADO evidence: " + blocked.Gates["merge"]);
            Check(f.View(watched).Lane == Lane.NeedsHuman && f.View(watched).Gates["merge"] is { State: "na", Label: "Local clean" } &&
                f.View(duplicate).Lane == Lane.Blocked && f.View(other).LocalMerge is null && f.View(hidden).LocalMerge is null &&
                f.View(draft).LocalMerge is null, "Wrong watched, duplicate or unmonitored evidence");
            f.Clock.Advance(TimeSpan.FromHours(1));
            f.Policies.Add(JsonNode.Parse("""{"evaluationId":"ci","status":"rejected","configuration":{"isBlocking":true,"type":{"id":"0609b952-1397-4640-95ec-e00a01b2c241","displayName":"Build"}}}"""));
            await Refresh();
            Check(f.View(watched).Lane == Lane.Blocked && f.View(watched).Gates["merge"].Label == "Local clean" &&
                f.View(watched).Gates["build"].State == "fail", "Local clean overrode a failed policy");
            Check(fetches == 1 && f.Patches.Count == 0 && f.Reads(mine) == 2, "Warm poll fetched or PATCHed instead of reading");
            f.Policies.Clear();
            await Refresh();
            mine.Source = clean;
            await service.RefreshOneAsync(other.Key);
            Check(f.View(mine).CurrentSourceCommit == clean && f.View(mine).Gates["merge"].Label == "Local clean" &&
                f.View(mine).Lane == Lane.NeedsHuman && f.View(duplicate).Lane == Lane.Blocked && fetches == 1,
                "Refreshing a child left its parent blocked on a cached conflict for the old source");
            mine.Source = conflict;
            await service.RefreshOneAsync(other.Key);
            Check(f.View(mine).Lane == Lane.Blocked && fetches == 1, "A returning source did not reuse its cached conflict");
            f.Heads[GitRepo] = baseline;
            mine.Preview = main;
            await service.RefreshOneAsync(mine.Key);
            await service.LocalChecks.WaitAsync(ct);
            Check(f.View(mine).Gates["merge"].Label == "Local clean" && f.View(mine).Lane == Lane.NeedsHuman &&
                f.View(duplicate).Gates["merge"].Label == "Local clean" && fetches == 2,
                "A single-row refresh observed a shared target move but retained a false conflict");
            f.Heads[GitRepo] = main;
            mine.Preview = baseline;
            watched.Source = await Commit("shared", "new source");
            await Refresh();
            Check(f.View(watched).Lane == Lane.Blocked && f.View(mine).Lane == Lane.Blocked && fetches == 3,
                "New source did not enter Blocked or returning pair was not reused");
            f.Complete(mine);
            watched.MergeStatus = "rejectedByPolicy";
            await Refresh();
            Check(f.View(mine).Gates["merge"].Label == "Clean" && f.View(watched).Gates["merge"].Label == "Rejected" &&
                f.View(watched).Lane == Lane.Blocked && fetches == 3, "Git superseded fresh ADO or rejection");
            f.HeadFailure = HttpStatusCode.Forbidden;
            await Refresh();
            Check(f.View(duplicate).LocalMerge is null && f.View(duplicate).Gates["merge"].Label == "Check error",
                "Unknown heads reused a conflict");
            f.HeadFailure = null;
            await Refresh();
            Check((await service.RestartMergeAsync(duplicate.Key)).Requested && f.Patches.SequenceEqual([duplicate.Key]) &&
                f.View(duplicate).Gates["merge"].Label == "Queued", "Local answer blocked explicit ADO re-check");
            Check(await Git("status", "--porcelain") == "" && await Git("rev-parse", "HEAD") == watched.Source,
                "Git check modified the source checkout");
        }
        finally { await MergeOrderGit.DeleteOwnedDirectoryAsync(root); }
        Check(cache is not null && !Directory.Exists(cache), "Bare cache survived service shutdown");
    }

    static async Task LocalStackAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fetches = new List<string[]>();
        using var f = new Fixture(async (info, token) =>
        {
            fetches.Add(info.ArgumentList.Where(a => a.StartsWith('+')).Select(a => a[1..41]).ToArray());
            if (fetches.Count == 1)
            {
                entered.SetResult();
                await release.Task.WaitAsync(token);
            }
            return new(1, [], "", false);
        });
        await using var service = f.Service;
        var parent = f.Add(GitRepo); parent.Source = parent.SourcePreview = Fixture.New;
        var child = f.Add(GitRepo, 2); child.Target = parent.Branch; child.Source = new string('c', 40);
        var fork = f.Add(GitRepo, 3); fork.Fork = "fork"; fork.Branch = parent.Branch;
        fork.Author = "other"; fork.Source = new string('d', 40);
        f.Heads[GitRepo] = new string('e', 40);
        await service.RefreshAsync().WaitAsync(ct);
        await entered.Task.WaitAsync(ct);
        var previous = f.View(parent);
        previous.ReviewVote = new("me", "Offline", 0, true, "", new("me", parent.Source, f.Heads[GitRepo],
            "refs/heads/" + parent.Branch, "refs/heads/main", 1, 0));
        parent.Source = new string('f', 40);
        await service.RefreshOneAsync(child.Key).WaitAsync(ct);
        var changed = f.View(parent);
        Check(changed.CurrentSourceCommit == parent.Source && previous.CurrentSourceCommit == Fixture.New &&
            changed.LastMergeSourceCommit == Fixture.New && changed.MergeOrderSourceCommit == previous.MergeOrderSourceCommit &&
            changed.ReviewVote is { CanApprove: false, Target: null } && f.Reads(parent) == 1,
            "A child's target read did not update its parent's live source separately from PR and approval evidence");
        await service.RefreshOneAsync(fork.Key).WaitAsync(ct);
        Check(f.View(parent).CurrentSourceCommit == parent.Source && f.View(child).CurrentTargetCommit == parent.Source,
            "Same-named fork source replaced the target repository's branch");
        parent.Source = new string('1', 40);
        await service.RefreshOneAsync(parent.Key).WaitAsync(ct);
        Check(f.View(child).CurrentTargetCommit == parent.Source, "A parent source read did not advance the child's target");
        release.SetResult();
        await service.LocalChecks.WaitAsync(ct);
        Check(fetches.Count == 2 && fetches[1].ToHashSet().SetEquals([parent.Source, child.Source, f.Heads[GitRepo]]) &&
            f.View(parent).Gates["merge"].Label == "Git error" && f.View(child).Gates["merge"].Label == "Git error" &&
            f.Patches.Count == 0, "Obsolete batch applied to moved pins or intermediate revisions were fetched");
    }

    static async Task LocalMergeLifetimeAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fetches = 0;
        using var f = new Fixture(async (_, token) =>
        {
            if (++fetches == 1)
            {
                entered.SetResult();
                await release.Task.WaitAsync(token);
            }
            if (fetches == 3)
            {
                stopping.SetResult();
                await Task.Delay(Timeout.Infinite, token);
            }
            return new(1, [], "private transport output", false);
        });
        await using var service = f.Service;
        var mine = f.Add(GitRepo); mine.Preview = Fixture.New;
        var friend = f.Add(GitRepo, 2); friend.Author = "friend"; friend.Preview = Fixture.New;
        f.Store.Current.Whitelist.Add("friend");
        await service.RefreshAsync().WaitAsync(ct);
        await entered.Task.WaitAsync(ct);
        Check(f.View(mine).Gates["merge"].Label == "Checking Git", "Local work not visible");
        f.Store.Current.Whitelist.Clear();
        service.ApplyMonitoringSettings();
        f.Complete(mine);
        await service.RefreshOneAsync(mine.Key).WaitAsync(ct);
        release.SetResult();
        await service.LocalChecks.WaitAsync(ct);
        Check(f.View(mine).Gates["merge"].Label == "Clean" && f.View(friend).LocalMerge is null && fetches == 1,
            "Late fetch replaced fresh ADO or updated a no-longer-watched PR");
        mine.Preview = Fixture.New;
        await service.RefreshAsync();
        await service.LocalChecks.WaitAsync(ct);
        Check(f.View(mine).Gates["merge"] is { State: "warn", Label: "Git error", Detail: { } detail } &&
            detail.Contains("could not fetch") && !detail.Contains("private"), "Failed fetch was hidden, trusted or leaked output");
        f.ReturnQueued = false;
        await service.RefreshAsync();
        Check(fetches == 2 && f.Patches.SequenceEqual([mine.Key]), "Git failure did not back off and leave ADO recovery available");
        mine.Source = new string('c', 40);
        await service.RefreshAsync();
        await stopping.Task.WaitAsync(ct);
        await service.DisposeAsync().AsTask().WaitAsync(ct);
        Check(f.View(mine).LocalMerge?.State == "pending", "Shutdown published obsolete work");
    }

    sealed class Clock : TimeProvider
    {
        DateTimeOffset _now = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
        public bool FailNextRead;
        public override DateTimeOffset GetUtcNow()
        {
            if (!FailNextRead) return _now;
            FailNextRead = false;
            throw new InvalidOperationException("Fixture clock unavailable.");
        }
        public void Advance(TimeSpan span) => _now += span;
    }

    sealed class PullRequest(string repo, int id)
    {
        public string Repo = repo;
        public int Id = id;
        public string Key => $"{RepoId(Repo)}:{Id}";
        public string Status = "active";
        public string MergeStatus = "succeeded";
        public string? MergeFailure;
        public string Source = Fixture.Old;
        public string Branch = "topic-" + id;
        public string Target = "main";
        public string? SourcePreview = Fixture.Old;
        public string? Fork;
        public string? Preview = Fixture.Old;
        public string Author = "me";
        public bool Draft;
        public string? Closed;
        public JsonNode Json() => new JsonObject
        {
            ["pullRequestId"] = Id, ["title"] = "Offline PR " + Id, ["status"] = Status, ["isDraft"] = Draft, ["closedDate"] = Closed,
            ["mergeStatus"] = MergeStatus, ["sourceRefName"] = "refs/heads/" + Branch, ["targetRefName"] = "refs/heads/" + Target,
            ["mergeFailureMessage"] = MergeFailure,
            ["createdBy"] = new JsonObject { ["id"] = Author, ["displayName"] = Author },
            ["repository"] = new JsonObject { ["id"] = RepoId(Repo), ["name"] = Repo,
                ["project"] = new JsonObject { ["id"] = ProjectId(Repo) } },
            ["forkSource"] = Fork is null ? null : new JsonObject { ["repository"] = new JsonObject
                { ["id"] = Fork + "-id", ["project"] = new JsonObject { ["id"] = "fork-project-id" } } },
            ["lastMergeTargetCommit"] = Preview is null ? null : new JsonObject { ["commitId"] = Preview },
            ["lastMergeSourceCommit"] = SourcePreview is null ? null : new JsonObject { ["commitId"] = SourcePreview },
            ["mergeOptions"] = Options.DeepClone(),
            ["autoCompleteSetBy"] = new JsonObject { ["displayName"] = "Offline" },
            ["creationDate"] = "2026-10-01T00:00:00Z",
        };
        static JsonNode Options => Fixture.Options;
    }

    sealed class Fixture : HttpMessageHandler, IDisposable
    {
        public static string Old => new('a', 40);
        public static string New => new('b', 40);
        public static JsonNode Options => JsonNode.Parse("""{"disableRenames":true,"conflictAuthorshipCommits":false,"detectRenameFalsePositives":true}""")!;
        public readonly Clock Clock = new();
        public readonly SettingsStore Store = new(new AppSettings { Repos = [], RefreshSeconds = 120, MergeCheckMinutes = 10 });
        public readonly PrService Service;
        public readonly Dictionary<string, string> Heads = new();
        public readonly HashSet<string> FailLists = [];
        public readonly HashSet<string> FailPrs = [];
        public readonly List<string> Patches = [];
        public readonly List<JsonNode> PatchBodies = [];
        public readonly JsonArray Policies = [];
        public int Requeues;
        public Func<HttpStatusCode> RequeueResponse = () => HttpStatusCode.Accepted;
        public HttpStatusCode? HeadFailure;
        public bool DenyFork;
        public HttpStatusCode? PatchFailure;
        public string? PatchFailureKey;
        public bool ReturnQueued = true;
        public int CompletedNoise;
        public bool FailEnrichment;
        public (string Body, HttpStatusCode Status)? CompletedResponse;
        public int CompletedResponseStart;
        public readonly List<string> CompletedQueries = [];
        public Action<PullRequest, int>? BeforePrRead;
        public Action<PullRequest, int>? BeforeSourceHead;
        public Action? BeforeCompletedList;
        public TaskCompletionSource? HoldPatch;
        public TaskCompletionSource? HoldReadBack;
        public Func<Task>? BeforeToken;
        public TaskCompletionSource PatchEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReadBackEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly List<PullRequest> _prs = [];
        readonly ConcurrentDictionary<string, int> _prReads = new();
        readonly ConcurrentDictionary<string, int> _sourceReads = new();
        int _headReads;
        public int HeadReads => _headReads;
        readonly HttpClient _http;

        public Fixture(Func<ProcessStartInfo, CancellationToken, Task<MergeOrderCommand>>? fetch = null)
        {
            _http = new(this, disposeHandler: false);
            var ado = new AdoClient(_http, async _ =>
            {
                if (Interlocked.Exchange(ref BeforeToken, null) is { } hold) await hold();
                return new AuthenticationHeaderValue("Bearer", "offline");
            });
            Service = new(ado, Store, Clock) { LocalFetch = fetch ?? ((_, _) => throw new Exception("Unexpected Git fetch")) };
        }

        public PullRequest Add(string repo = "repo-one", int id = 1)
        {
            if (!Heads.ContainsKey(repo))
            {
                Heads[repo] = Old;
                Store.Current.Repos.Add(new RepoRef { Org = "offline", Project = "project", Repo = repo, RepoId = RepoId(repo), ProjectId = ProjectId(repo) });
            }
            var pr = new PullRequest(repo, id); _prs.Add(pr); return pr;
        }
        public PrView View(PullRequest pr) => Service.Find(pr.Key);
        public int Reads(PullRequest pr) => _prReads.GetValueOrDefault(pr.Key);
        public void Complete(PullRequest pr) { pr.MergeStatus = "succeeded"; pr.Preview = Heads[pr.Repo]; pr.SourcePreview = pr.Source; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Check(uri.Host == "dev.azure.com" && uri.AbsolutePath.StartsWith("/offline/"), "Fake handler received an unrelated origin");
            var path = uri.AbsolutePath;
            JsonNode result;
            if (path.EndsWith("/connectionData"))
                result = JsonNode.Parse("""{"authenticatedUser":{"id":"me","providerDisplayName":"Offline"}}""")!;
            else if (path.Contains("/policy/evaluations") && request.Method == HttpMethod.Patch)
            {
                Requeues++;
                Check(uri.PathAndQuery == "/offline/project/_apis/policy/evaluations/ci?api-version=7.1-preview" &&
                    await request.Content!.ReadAsStringAsync(ct) == "{}", "Unexpected re-queue route or body");
                var status = RequeueResponse();
                var response = Response("""{"message":"policy unavailable"}""", status);
                response.Headers.RetryAfter = new(TimeSpan.Zero);
                return response;
            }
            else if (path.Contains("/policy/evaluations") && FailEnrichment)
                return Response("""{"message":"policy read denied"}""", HttpStatusCode.Forbidden);
            else if (path.Contains("/policy/evaluations"))
                result = new JsonObject { ["value"] = Policies.DeepClone() };
            else
            {
                var tail = path.Split("/repositories/")[1].Split('/');
                var repo = tail[0] == GitRepoId ? GitRepo : tail[0].EndsWith("-id") ? tail[0][..^3] : tail[0];
                if (tail.Length == 1 && repo == GitRepo)
                    result = new JsonObject { ["id"] = GitRepoId, ["project"] = new JsonObject { ["id"] = GitProjectId },
                        ["remoteUrl"] = $"https://offline@dev.azure.com/offline/project/_git/{GitRepo}" };
                else if (tail[1] == "refs")
                {
                    Check(Uri.UnescapeDataString(uri.Query).StartsWith("?filter=heads/"), "Wrong ref filter");
                    var branch = Uri.UnescapeDataString(uri.Query).Split('&')[0]["?filter=heads/".Length..];
                    if (branch == "main") Interlocked.Increment(ref _headReads);
                    if (branch == "main" && HeadFailure is { } failure)
                        return Response(failure == HttpStatusCode.OK ? """{"value":[]}""" : """{"message":"ref read denied"}""", failure);
                    string commit;
                    if (branch == "main") commit = Heads[repo];
                    else
                    {
                        var owner = _prs.Single(p => (p.Fork ?? p.Repo) == repo && branch == p.Branch);
                        if (owner.Fork is not null)
                        {
                            Check(path.StartsWith("/offline/fork-project-id/"), "Fork project scope was lost");
                            if (DenyFork) return Response("""{"message":"fork read denied"}""", HttpStatusCode.Forbidden);
                        }
                        BeforeSourceHead?.Invoke(owner, _sourceReads.AddOrUpdate(owner.Key, 1, (_, n) => n + 1));
                        commit = owner.Source;
                    }
                    result = new JsonObject { ["value"] = new JsonArray(new JsonObject { ["name"] = $"refs/heads/{branch}-extra", ["objectId"] = New },
                        new JsonObject { ["name"] = $"refs/heads/{branch}", ["objectId"] = commit }) };
                }
                else if (tail.Length == 2 && uri.Query.Contains("searchCriteria.status=completed"))
                {
                    Check(Heads.ContainsKey(repo), "Unknown repository");
                    CompletedQueries.Add(Uri.UnescapeDataString(uri.Query));
                    BeforeCompletedList?.Invoke();
                    var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
                    var skip = int.TryParse(query["$skip"], out var offset) ? offset : 0;
                    var top = int.TryParse(query["$top"], out var limit) ? limit : int.MaxValue;
                    if (skip >= CompletedResponseStart && CompletedResponse is { } r) return Response(r.Body, r.Status);
                    var noise = Enumerable.Range(9000, CompletedNoise).Select(n => { var x = new PullRequest(repo, n) { Status = "completed", Author = "stranger", Closed = "2026-10-31T00:00:00Z" }; return x.Json(); });
                    var completed = _prs.Where(p => p.Repo == repo && p.Status != "active").Select(p => p.Json()).Concat(noise);
                    result = new JsonObject { ["value"] = new JsonArray(completed.Skip(skip).Take(top).ToArray()) };
                }
                else if (tail.Length == 2)
                {
                    Check(uri.Query.Contains("searchCriteria.status=active"), "Not an active list");
                    if (FailLists.Contains(repo)) return Response("""{"message":"list denied"}""", HttpStatusCode.Forbidden);
                    result = new JsonObject { ["value"] = new JsonArray(_prs.Where(p => p.Repo == repo && p.Status == "active").Select(p => p.Json()).ToArray()) };
                }
                else
                {
                    var pr = _prs.Single(p => p.Repo == repo && p.Id == int.Parse(tail[2]));
                    if (request.Method == HttpMethod.Patch)
                    {
                        Check(tail.Length == 3, "Restart used the wrong endpoint");
                        var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
                        Check(body.AsObject().Count == 1 && JsonNode.DeepEquals(body["mergeOptions"], Options), "Restart altered options, policy or completion state");
                        Patches.Add(pr.Key); PatchBodies.Add(body); PatchEntered.TrySetResult();
                        if (HoldPatch is not null) await HoldPatch.Task.WaitAsync(ct);
                        if (PatchFailure is { } failure && (PatchFailureKey is null || PatchFailureKey == pr.Key))
                            return Response("""{"message":"restart denied"}""", failure);
                        if (ReturnQueued) pr.MergeStatus = "queued";
                        result = pr.Json();
                    }
                    else if (tail.Length == 3)
                    {
                        var read = _prReads.AddOrUpdate(pr.Key, 1, (_, n) => n + 1);
                        BeforePrRead?.Invoke(pr, read);
                        if (read == 3 && HoldReadBack is not null)
                        {
                            ReadBackEntered.TrySetResult();
                            await HoldReadBack.Task.WaitAsync(ct);
                        }
                        if (FailPrs.Contains(pr.Key)) return Response("""{"message":"PR read denied"}""", HttpStatusCode.Forbidden);
                        result = pr.Json();
                    }
                    else if (tail[3] == "threads" || tail[3] == "iterations")
                        result = JsonNode.Parse("""{"value":[]}""")!;
                    else throw new Exception("Unexpected fake request: " + request.Method + " " + path);
                }
            }
            Check(request.Method == HttpMethod.Get || request.Method == HttpMethod.Patch, "Unexpected side effect");
            return Response(result.ToJsonString());
        }

        static HttpResponseMessage Response(string text, HttpStatusCode status = HttpStatusCode.OK) => new(status)
        {
            Content = new StringContent(text, Encoding.UTF8, "application/json"),
        };
        protected override void Dispose(bool disposing) { if (disposing) _http.Dispose(); base.Dispose(disposing); }
    }
}
