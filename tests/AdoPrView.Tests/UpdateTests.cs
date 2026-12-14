using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AdoPrView;

static class UpdateTests
{
    static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }

    static readonly byte[] Payload = Encoding.UTF8.GetBytes("synthetic installer bytes");
    static readonly string Digest = "sha256:" + Convert.ToHexString(SHA256.HashData(Payload)).ToLowerInvariant();

    static string Release(string tag, string? assetName = null, string? digest = null, long? size = null, string? url = null) => new JsonObject
    {
        ["tag_name"] = tag,
        ["html_url"] = "https://github.com/alanmeadows/adoprview/releases/tag/" + tag,
        ["assets"] = new JsonArray(new JsonObject
        {
            ["name"] = assetName ?? $"AdoPrView-{tag}-win-x64-setup.exe",
            ["browser_download_url"] = url ?? $"https://github.com/alanmeadows/adoprview/releases/download/{tag}/AdoPrView-{tag}-win-x64-setup.exe",
            ["size"] = size ?? Payload.Length,
            ["digest"] = digest ?? Digest,
        }),
    }.ToJsonString();

    static UpdateService Service(string root, string release, byte[]? download = null, HttpStatusCode status = HttpStatusCode.OK,
        string appDir = @"C:\Apps\AdoPrView", string? registered = @"C:\Apps\AdoPrView\") =>
        new(new FakeHandler(request =>
        {
            if (request.RequestUri!.Host == "api.github.com")
            {
                Check(request.Headers.UserAgent.ToString() == "AdoPrView/0.1.3" &&
                    request.Headers.Accept.ToString() == "application/vnd.github+json", "Check request headers are wrong");
                return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(release) });
            }
            Check(request.RequestUri.Host == "github.com", "Download did not use the release asset URL");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(download ?? Payload) });
        }), new Version(0, 1, 3), root, appDir, () => registered);

    public static async Task Run(Func<string, Func<Task>, Task> test)
    {
        await test("update check finds newer release and gates one-click install on registered location", () => InDir(async dir =>
        {
            var state = await Service(dir, Release("v0.2.0")).CheckAsync(default);
            Check(state is { Available: true, CanInstall: true, Latest: "0.2.0", Current: "0.1.3", Error: null, CheckedAt: not null } &&
                state.ReleaseUrl!.EndsWith("/v0.2.0"), "Newer release was not offered");
            foreach (var registered in new[] { @"D:\Elsewhere", null })
            {
                state = await Service(dir, Release("v0.2.0"), registered: registered).CheckAsync(default);
                Check(state is { Available: true, CanInstall: false, Error: null }, "Unregistered copy was offered one-click install");
            }
        }));
        static HttpResponseMessage ReleaseResponse(string tag) => new(HttpStatusCode.OK) { Content = new StringContent(Release(tag)) };

        static (UpdateService Service, FakeHandler Handler, TaskCompletionSource<HttpResponseMessage> First) HoldFirstCheck(string? root = null)
        {
            var first = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var requests = 0;
            var handler = new FakeHandler(request =>
            {
                if (request.RequestUri!.Host == "api.github.com")
                    return ++requests == 1 ? first.Task : Task.FromResult(ReleaseResponse("v0.3.0"));
                Check(request.RequestUri.AbsolutePath.EndsWith("/AdoPrView-v0.3.0-win-x64-setup.exe"), "Stale installer was downloaded");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Payload) });
            });
            return (new UpdateService(handler, new Version(0, 1, 3), updatesRoot: root, installLocation: () => AppContext.BaseDirectory), handler, first);
        }

        await test("update check shares an in-flight request but refreshes after completion", async () =>
        {
            var (service, handler, first) = HoldFirstCheck();
            using var lifetime = new CancellationTokenSource();
            var automatic = service.CheckAsync(lifetime.Token);
            var manual = service.CheckAsync(lifetime.Token);
            Check(handler.Calls == 1 && !manual.IsCompleted, "Manual check did not join the pending request");
            first.SetResult(ReleaseResponse("v0.2.0"));
            var state = await automatic;
            Check(state is { Latest: "0.2.0", CanInstall: true } && ReferenceEquals(state, await manual) &&
                ReferenceEquals(state, service.Current), "Overlapping checks did not share the published result");
            var next = await service.CheckAsync(lifetime.Token);
            Check(handler.Calls == 2 && next.Latest == "0.3.0" && service.Current == next, "Completed check was reused");
        });
        await test("update check cancellation reaches both callers even when HTTP ignores cancellation", async () =>
        {
            var (service, handler, first) = HoldFirstCheck();
            using var lifetime = new CancellationTokenSource();
            var automatic = service.CheckAsync(lifetime.Token);
            var manual = service.CheckAsync(lifetime.Token);
            lifetime.Cancel();
            var replacement = service.CheckAsync(default);
            Check(handler.Calls == 1 && !replacement.IsCompleted, "Replacement check overlapped the canceled request");
            first.SetResult(ReleaseResponse("v0.2.0"));
            foreach (var check in new[] { automatic, manual })
            {
                try { await check; Check(false, "Canceled check returned a state"); }
                catch (OperationCanceledException) { }
            }
            Check((await replacement).Latest == "0.3.0" && handler.Calls == 2,
                "Replacement lifetime could not check again");
        });
        await test("update check cancellation while queued does not release the active check", async () =>
        {
            var (service, handler, first) = HoldFirstCheck();
            var active = service.CheckAsync(default);
            using var queuedLifetime = new CancellationTokenSource();
            var queued = service.CheckAsync(queuedLifetime.Token);
            queuedLifetime.Cancel();
            try { await queued; Check(false, "Canceled queued check returned a state"); }
            catch (OperationCanceledException) { }
            var replacement = service.CheckAsync(default);
            Check(handler.Calls == 1 && !replacement.IsCompleted, "Canceled waiter allowed overlapping checks");
            first.SetResult(ReleaseResponse("v0.2.0"));
            Check((await active).Latest == "0.2.0" && (await replacement).Latest == "0.3.0" && handler.Calls == 2,
                "Queued cancellation prevented the replacement check");
        });
        await test("update check from a replaced lifetime cannot publish a late response", () => InDir(async dir =>
        {
            var (service, handler, first) = HoldFirstCheck(dir);
            using var old = new CancellationTokenSource();
            var pending = service.CheckAsync(old.Token);
            var replacement = service.CheckAsync(default);
            Check(handler.Calls == 1 && !replacement.IsCompleted, "Replacement lifetime overlapped the previous request");
            first.SetResult(ReleaseResponse("v0.1.3"));
            Check((await pending).Latest == "0.1.3", "Previous lifetime returned the wrong release");
            var current = await replacement;
            Check(handler.Calls == 2 && current is { Latest: "0.3.0", CanInstall: true } && service.Current == current,
                "Replacement lifetime did not publish its fresh result");
            var path = await service.DownloadAsync(default);
            Check(Path.GetFileName(path) == "AdoPrView-v0.3.0-win-x64-setup.exe", "Late response displaced the replacement installer");
            service.Abandon(path);
        }));
        await test("update check ignores equal and older releases", () => InDir(async dir =>
        {
            foreach (var tag in new[] { "v0.1.3", "v0.1.2", "v0.0.9" })
            {
                var state = await Service(dir, Release(tag)).CheckAsync(default);
                Check(state is { Available: false, CanInstall: false, Error: null } && state.Latest == tag[1..], "Non-newer release offered: " + tag);
            }
        }));
        await test("update check reports malformed releases and HTTP failures without offering an update", () => InDir(async dir =>
        {
            var cases = new (string Name, UpdateService Service)[]
            {
                ("bad tag", Service(dir, Release("0.2.0"))),
                ("prerelease tag", Service(dir, Release("v0.2.0-beta"))),
                ("missing asset", Service(dir, Release("v0.2.0", assetName: "AdoPrView-v0.2.0-win-x64.zip"))),
                ("missing digest", Service(dir, Release("v0.2.0", digest: ""))),
                ("invalid digest", Service(dir, Release("v0.2.0", digest: "sha1:abc"))),
                ("zero size", Service(dir, Release("v0.2.0", size: 0))),
                ("foreign url", Service(dir, Release("v0.2.0", url: "https://example.com/setup.exe"))),
                ("http 403", Service(dir, "{}", status: HttpStatusCode.Forbidden)),
            };
            foreach (var (name, service) in cases)
            {
                var state = await service.CheckAsync(default);
                Check(state is { Available: false, CanInstall: false, Error: not null } && service.Current == state, "No error for " + name);
                try { await service.DownloadAsync(default); Check(false, "Download allowed after " + name); }
                catch (InvalidOperationException) { }
            }
        }));
        await test("update check keeps a validated offer through an outage but drops a revoked installer", () => InDir(async dir =>
        {
            var release = Release("v0.2.0");
            var status = HttpStatusCode.OK;
            var service = new UpdateService(new FakeHandler(request => Task.FromResult(request.RequestUri!.Host == "api.github.com"
                ? new HttpResponseMessage(status) { Content = new StringContent(release) }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Payload) })),
                new Version(0, 1, 3), dir, dir, () => dir);
            var offer = await service.CheckAsync(default);
            status = HttpStatusCode.ServiceUnavailable;
            var failed = await service.CheckAsync(default);
            Check(failed.Error?.Contains("503") == true && service.Current == failed &&
                failed == offer with { CheckedAt = failed.CheckedAt, Error = failed.Error }, "Outage lost the validated offer");
            var path = await service.DownloadAsync(default);
            try { Check(File.ReadAllBytes(path).AsSpan().SequenceEqual(Payload), "Retained installer did not download"); }
            finally { service.Abandon(path); }

            status = HttpStatusCode.OK;
            var recovered = await service.CheckAsync(default);
            Check(recovered == offer with { CheckedAt = recovered.CheckedAt }, "Recovery changed the offer or kept the error");

            foreach (var revoked in new[] { HttpStatusCode.OK, HttpStatusCode.NotFound })
            {
                status = revoked;
                release = Release("v0.2.0", digest: "");
                Check(await service.CheckAsync(default) is { Available: false, CanInstall: false, Error: not null },
                    $"Missing digest or release retained the previous offer ({status})");
                try { await service.DownloadAsync(default); Check(false, "Download allowed after revocation"); }
                catch (InvalidOperationException) { }

                status = HttpStatusCode.OK;
                release = Release("v0.2.0");
                Check((await service.CheckAsync(default)).CanInstall, "Valid replacement was not offered");
            }
        }));
        await test("update download verifies installer, sweeps stale attempts and holds the handoff lock", () => InDir(async dir =>
        {
            var stale = Directory.CreateDirectory(Path.Combine(dir, Guid.NewGuid().ToString("N"))).FullName;
            File.WriteAllText(Path.Combine(stale, "old.exe"), "old");
            var unrelated = Directory.CreateDirectory(Path.Combine(dir, "keep")).FullName;
            var service = Service(dir, Release("v0.2.0"));
            await service.CheckAsync(default);
            var path = await service.DownloadAsync(default);
            Check(File.ReadAllBytes(path).AsSpan().SequenceEqual(Payload) && Path.GetFileName(path) == "AdoPrView-v0.2.0-win-x64-setup.exe" &&
                Path.GetDirectoryName(Path.GetDirectoryName(path)) == dir && !Directory.Exists(stale) && Directory.Exists(unrelated),
                "Installer was not staged in a fresh attempt dir, or the sweep touched a non-attempt dir");
            foreach (var other in new[] { service, Service(dir, Release("v0.2.0")) })
            {
                await other.CheckAsync(default);
                try { await other.DownloadAsync(default); Check(false, "Second update handoff was allowed"); }
                catch (InvalidOperationException ex) { Check(ex.Message == "Another ADO PR View update is already in progress.", "Wrong busy message"); }
            }
            Check(File.Exists(path), "Rejected handoff disturbed the staged installer");
            service.Abandon(path);
            Check(!Directory.Exists(Path.GetDirectoryName(path)), "Abandoned handoff left its installer");
            var retried = await service.DownloadAsync(default);
            Check(File.Exists(retried), "Upgrade could not be retried after abandoning a handoff");
            service.Abandon(path);
            var rival = Service(dir, Release("v0.2.0"));
            await rival.CheckAsync(default);
            try { await rival.DownloadAsync(default); Check(false, "Abandoning a stale handoff released the current one"); }
            catch (InvalidOperationException) { }
            Check(File.Exists(retried), "Abandoning a stale handoff removed the current installer");
            service.Abandon(retried);
        }));
        await test("blocked upgrade shutdown never hands off setup and allows a retry", () => InDir(async dir =>
        {
            var service = Service(dir, Release("v0.2.0"));
            await service.CheckAsync(default);
            var path = await service.DownloadAsync(default);
            string? launch = "unset";
            try
            {
                launch = await MainWindow.TeardownForUpdateAsync(() => throw new InvalidOperationException("Copilot task still running"), service, () => path);
                Check(false, "Blocked teardown did not stop the shutdown");
            }
            catch (InvalidOperationException ex) { Check(ex.Message == "Copilot task still running", "Blocked teardown error was replaced"); }
            Check(launch == "unset", "Blocked teardown handed off setup");
            Check(!Directory.Exists(Path.GetDirectoryName(path)), "Blocked teardown left the staged installer");
            var retried = await service.DownloadAsync(default);
            Check(await MainWindow.TeardownForUpdateAsync(() => Task.CompletedTask, service, () => retried) == retried && File.Exists(retried),
                "Completed teardown did not hand off the retried installer");
            service.Abandon(retried);
        }));
        await test("update download rejects hash or size mismatches and allows a retry", () => InDir(async dir =>
        {
            foreach (var bad in new[] { Encoding.UTF8.GetBytes("synthetic installer BYTES"), Payload[..^1] })
            {
                var service = Service(dir, Release("v0.2.0"), download: bad);
                await service.CheckAsync(default);
                try { await service.DownloadAsync(default); Check(false, "Corrupt installer accepted"); }
                catch (InvalidDataException) { }
                Check(Directory.GetDirectories(dir).Length == 0, "Corrupt installer was left on disk");
            }
            var retry = Service(dir, Release("v0.2.0"));
            await retry.CheckAsync(default);
            var staged = await retry.DownloadAsync(default);
            Check(File.Exists(staged), "Retry after failed download was blocked");
            retry.Abandon(staged);
        }));
        await test("update download rechecks the registered install location", () => InDir(async dir =>
        {
            string? registered = @"C:\Apps\AdoPrView";
            var service = new UpdateService(new FakeHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Release("v0.2.0")) })),
                new Version(0, 1, 3), dir, @"C:\Apps\AdoPrView", () => registered);
            Check((await service.CheckAsync(default)).CanInstall, "Registered copy was not installable");
            registered = @"D:\Moved";
            try { await service.DownloadAsync(default); Check(false, "Download ignored a changed install location"); }
            catch (InvalidOperationException) { }
        }));
        await test("update installer start info requests silent in-place update", () =>
        {
            var info = UpdateService.InstallerStartInfo(@"C:\Updates\abc\AdoPrView-v0.2.0-win-x64-setup.exe");
            Check(info.FileName.EndsWith("setup.exe") && info.WorkingDirectory == @"C:\Updates\abc" && !info.UseShellExecute &&
                info.ArgumentList.SequenceEqual(["/SILENT", "/NORESTART", "/UPDATE"]), "Installer arguments are wrong");
            return Task.CompletedTask;
        });
        await test("background update loop checks hourly, retries failures after 30 minutes and stops on cancellation", async () =>
        {
            UpdateState Ok(string latest) => new("0.1.3", latest, latest != "0.1.3", true, null, DateTimeOffset.UnixEpoch, null);
            var results = new Queue<UpdateState>([Ok("0.1.3"), Ok("0.1.3") with { Latest = null, Error = "Update check failed: offline" }, Ok("0.2.0"), Ok("0.2.0")]);
            var events = new List<string>();
            using var cts = new CancellationTokenSource();
            await MainWindow.RunUpdateLoopAsync(
                ct => { ct.ThrowIfCancellationRequested(); var s = results.Dequeue(); events.Add("check " + (s.Error is null ? s.Latest : "error")); return Task.FromResult(s); },
                s => s.Latest == "0.2.0" && events.Count(e => e == "check 0.2.0") == 1 ? throw new InvalidOperationException("delivery") : Task.CompletedTask,
                ex => events.Add("delivery-failed"),
                (delay, ct) => { events.Add("wait " + delay.TotalMinutes); if (results.Count == 0) cts.Cancel(); ct.ThrowIfCancellationRequested(); return Task.CompletedTask; },
                cts.Token);
            Check(events.SequenceEqual(["check 0.1.3", "wait 60", "check error", "wait 30", "check 0.2.0", "delivery-failed", "wait 60", "check 0.2.0", "wait 60"]),
                "Update loop cadence was " + string.Join(", ", events));

            var checks = 0;
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            await MainWindow.RunUpdateLoopAsync(ct => { checks++; ct.ThrowIfCancellationRequested(); return Task.FromResult(Ok("0.2.0")); },
                _ => throw new Exception("published after cancellation"), _ => { }, (_, _) => Task.CompletedTask, canceled.Token);
            Check(checks == 1, "Canceled update loop did not stop at the check");
        });
        await test("update desktop notice waits for an inactive window and enabled tray notifications, once per version", () =>
        {
            var available = new UpdateState("0.1.3", "0.2.0", true, true, null, DateTimeOffset.UnixEpoch, null);
            string? announced = null;
            var shown = new List<string>();
            bool Try(UpdateState s, bool notifications = true, bool tray = true, bool active = false) =>
                MainWindow.TryAnnounceUpdate(s, ref announced, notifications, tray, active, shown.Add);

            Check(!Try(available, active: true) && announced is null, "Foreground window recorded or showed the update notice");
            Check(!Try(available, notifications: false) && !Try(available, tray: false) && announced is null,
                "Disabled or hidden tray notifications recorded the update notice");
            Check(!Try(available with { Available = false }) && !Try(available with { Latest = null }) && announced is null, "Unavailable update was announced");
            Check(Try(available) && announced == "0.2.0", "Background window with notifications enabled missed the update notice");
            Check(!Try(available) && !Try(available, active: true), "Same version was announced twice");
            Check(Try(available with { Latest = "0.2.1" }) && announced == "0.2.1", "A newer version was not announced");
            Check(shown.SequenceEqual(["0.2.0", "0.2.1"]), "Unexpected notices: " + string.Join(", ", shown));

            announced = null;
            Check(Throws(() => MainWindow.TryAnnounceUpdate(available, ref announced, true, true, false, _ => throw new InvalidOperationException("tray"))) &&
                announced is null, "A failed notice was recorded as announced");
            return Task.CompletedTask;
        });
        await test("failed WebView pushes still announce a release once on the first eligible background check", async () =>
        {
            var available = new UpdateState("0.1.3", "0.2.0", true, true, null, DateTimeOffset.UnixEpoch, null);
            var pushError = new InvalidOperationException("WebView");
            var failures = new List<Exception>();
            var shown = new List<string>();
            string? announced = null;
            var checks = 0;
            using var cts = new CancellationTokenSource();
            await MainWindow.RunUpdateLoopAsync(
                _ => { checks++; return Task.FromResult(available); },
                state => MainWindow.DeliverUpdateAsync(state, () => Task.FromException(pushError), () =>
                {
                    MainWindow.TryAnnounceUpdate(state, ref announced, true, true, checks == 1, latest => shown.Add($"{checks}: {latest}"));
                    return Task.CompletedTask;
                }),
                failures.Add,
                (delay, ct) =>
                {
                    Check(delay == TimeSpan.FromHours(1), "Delivery failure changed the update check interval");
                    if (checks == 3) cts.Cancel();
                    ct.ThrowIfCancellationRequested();
                    return Task.CompletedTask;
                }, cts.Token);
            Check(shown.SequenceEqual(["2: 0.2.0"]), "Unexpected desktop notices: " + string.Join(", ", shown));
            Check(failures.Count == 3 && failures.All(ex => ex == pushError), "The loop lost the original WebView error");
        });
        await test("update delivery finishes the push first and preserves both channel failures", async () =>
        {
            var available = new UpdateState("0.1.3", "0.2.0", true, true, null, DateTimeOffset.UnixEpoch, null);
            var push = new TaskCompletionSource();
            var notices = 0;
            var delivery = MainWindow.DeliverUpdateAsync(available, () => push.Task, () => { notices++; return Task.CompletedTask; });
            Check(notices == 0 && !delivery.IsCompleted, "Desktop delivery did not wait for the push");
            push.SetResult();
            await delivery;
            Check(notices == 1, "Desktop delivery did not follow the completed push");

            var pushError = new InvalidOperationException("WebView");
            var trayError = new InvalidOperationException("tray");
            Task Deliver(UpdateState state) => MainWindow.DeliverUpdateAsync(state, () => throw pushError, () => throw trayError);
            try { await Deliver(available with { Available = false }); throw new Exception("Missing push failure"); }
            catch (InvalidOperationException ex) when (ex == pushError) { }
            try { await Deliver(available); throw new Exception("Missing delivery failures"); }
            catch (AggregateException ex)
            {
                Check(ex.InnerExceptions.SequenceEqual([pushError, trayError]), "A delivery error was lost");
            }
        });
    }

    static bool Throws(Action action)
    {
        try { action(); return false; }
        catch (InvalidOperationException) { return true; }
    }

    static async Task InDir(Func<string, Task> body)
    {
        var dir = Path.Combine(Path.GetTempPath(), "ado-update-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try { await body(dir); }
        finally { Directory.Delete(dir, true); }
    }
}
