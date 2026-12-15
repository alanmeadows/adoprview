using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using AdoPrView;

static class AdoClientTests
{
    const string Url = "https://dev.azure.com/offline/project/_apis/test";
    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    static HttpResponseMessage Reply(HttpStatusCode status = HttpStatusCode.OK, RetryConditionHeaderValue? retry = null)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        response.Headers.RetryAfter = retry;
        return response;
    }

    static AdoClient Client(HttpClient http, int spacing = 20) =>
        new(http, _ => Task.FromResult(new AuthenticationHeaderValue("Bearer", "offline")), TimeSpan.FromMilliseconds(spacing));

    public static async Task Run(Func<string, Func<Task>, Task> test)
    {
        await test("ADO pacing spaces actual parallel dispatches without serializing responses or exceeding eight in flight", async () =>
        {
            var clock = Stopwatch.StartNew();
            var times = new List<TimeSpan>();
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int active = 0, maximum = 0;
            using var handler = new Handler(async (_, ct) =>
            {
                lock (times)
                {
                    times.Add(clock.Elapsed);
                    maximum = Math.Max(maximum, ++active);
                    if (times.Count == 8) release.SetResult();
                }
                await release.Task.WaitAsync(ct);
                lock (times) active--;
                return Reply();
            });
            using var http = new HttpClient(handler);
            var client = Client(http);
            await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => client.GetAsync(Url))).WaitAsync(TimeSpan.FromSeconds(10));
            Check(maximum == 8 && times.Count == 12, "Pacing serialized the network or changed the in-flight limit");
            Check(times.Zip(times.Skip(1), (a, b) => b - a).All(gap => gap >= TimeSpan.FromMilliseconds(18)),
                "Concurrent callers dispatched in a burst instead of using actual spaced slots");
        });

        await test("ADO pacing reserves from dispatch after a slow fresh send guard", async () =>
        {
            var clock = Stopwatch.StartNew();
            var times = new List<TimeSpan>();
            using var handler = new Handler((_, _) => { times.Add(clock.Elapsed); return Task.FromResult(Reply()); });
            using var http = new HttpClient(handler);
            var client = Client(http);
            await client.PatchOnceAsync(Url, new System.Text.Json.Nodes.JsonObject(), () => { Thread.Sleep(40); return true; });
            await client.GetAsync(Url);
            Check(times.Count == 2 && times[1] - times[0] >= TimeSpan.FromMilliseconds(18),
                "A slow guard consumed the next request's dispatch spacing");
        });

        await test("ADO pacing honors Retry-After on HTTP 200 without replay and releases waiters in spaced slots", async () =>
        {
            var clock = Stopwatch.StartNew();
            var times = new List<TimeSpan>();
            using var handler = new Handler((_, _) =>
            {
                times.Add(clock.Elapsed);
                return Task.FromResult(Reply(retry: times.Count == 1 ? new(TimeSpan.FromSeconds(1)) : null));
            });
            using var http = new HttpClient(handler);
            var client = Client(http);
            await client.GetAsync(Url);
            await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => client.GetAsync(Url)));
            Check(times.Count == 6 && times[1] - times[0] >= TimeSpan.FromMilliseconds(990), "Successful response was replayed or its cooldown ignored");
            Check(times.Skip(1).Zip(times.Skip(2), (a, b) => b - a).All(gap => gap >= TimeSpan.FromMilliseconds(18)),
                "Cooldown release let concurrent waiters stampede");
        });

        await test("ADO pacing applies 429 Retry-After to retries and other callers only once", async () =>
        {
            var clock = Stopwatch.StartNew();
            var times = new List<TimeSpan>();
            using var handler = new Handler((_, _) =>
            {
                times.Add(clock.Elapsed);
                return Task.FromResult(times.Count == 1 ? Reply(HttpStatusCode.TooManyRequests, new(TimeSpan.FromSeconds(1))) : Reply());
            });
            using var http = new HttpClient(handler);
            var client = Client(http);
            var retrying = client.GetAsync(Url);
            await Task.WhenAll(retrying, client.GetAsync(Url));
            Check(times.Count == 3 && times[1] - times[0] >= TimeSpan.FromMilliseconds(990) &&
                times[2] - times[1] >= TimeSpan.FromMilliseconds(18), "429 did not share one paced cooldown");
        });

        foreach (var status in new[] { HttpStatusCode.OK, HttpStatusCode.TooManyRequests, HttpStatusCode.ServiceUnavailable })
            await test($"ADO pacing observes Retry-After on once-only {status} write without replay", async () =>
            {
                var clock = Stopwatch.StartNew();
                var times = new List<TimeSpan>();
                int writes = 0;
                using var handler = new Handler((req, _) =>
                {
                    times.Add(clock.Elapsed);
                    if (req.Method != HttpMethod.Patch) return Task.FromResult(Reply());
                    writes++;
                    return Task.FromResult(Reply(status, new(TimeSpan.FromSeconds(1))));
                });
                using var http = new HttpClient(handler);
                var client = Client(http);
                try
                {
                    await client.PatchOnceAsync(Url, new System.Text.Json.Nodes.JsonObject());
                    Check(status == HttpStatusCode.OK, "Rejected write was reported successful");
                }
                catch (AdoException ex) { Check(ex.Status == status && status != HttpStatusCode.OK, "Wrong once-only write result"); }
                await client.GetAsync(Url);
                Check(writes == 1 && times.Count == 2 && times[1] - times[0] >= TimeSpan.FromMilliseconds(990),
                    "Once-only write was replayed or its shared cooldown lost");
            });

        await test("ADO pacing accepts HTTP-date Retry-After and later responses cannot shorten a shared cooldown", async () =>
        {
            var clock = Stopwatch.StartNew();
            var firstReply = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var times = new List<TimeSpan>();
            var deadline = DateTimeOffset.UtcNow.AddSeconds(1);
            using var handler = new Handler((_, _) =>
            {
                times.Add(clock.Elapsed);
                return times.Count switch
                {
                    1 => firstReply.Task,
                    2 => Task.FromResult(Reply(retry: new(deadline))),
                    _ => Task.FromResult(Reply()),
                };
            });
            using var http = new HttpClient(handler);
            var client = Client(http);
            var first = client.GetAsync(Url);
            await client.GetAsync(Url);
            firstReply.SetResult(Reply(retry: new(TimeSpan.FromMilliseconds(1))));
            await first;
            await client.GetAsync(Url);
            Check(times.Count == 3 && DateTimeOffset.UtcNow >= deadline && times[2] >= TimeSpan.FromMilliseconds(950),
                "HTTP-date was ignored or a later short cooldown replaced the longer one");
        });

        await test("ADO pacing rechecks an extended deadline while a caller is already waiting", async () =>
        {
            var clock = Stopwatch.StartNew();
            var firstReply = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var times = new List<TimeSpan>();
            using var handler = new Handler((_, _) =>
            {
                times.Add(clock.Elapsed);
                return times.Count switch
                {
                    1 => firstReply.Task,
                    2 => Task.FromResult(Reply(retry: new(TimeSpan.FromSeconds(1)))),
                    _ => Task.FromResult(Reply()),
                };
            });
            using var http = new HttpClient(handler);
            var client = Client(http);
            var first = client.GetAsync(Url);
            await client.GetAsync(Url);
            var waiting = client.GetAsync(Url);
            firstReply.SetResult(Reply(retry: new(TimeSpan.FromSeconds(2))));
            await Task.WhenAll(first, waiting);
            Check(times.Count == 3 && times[2] >= TimeSpan.FromMilliseconds(1990), "An already waiting request bypassed an extended deadline");
        });

        await test("ADO pacing cancellation releases admission and beforeSend checks happen after the wait", async () =>
        {
            int sent = 0, checks = 0;
            using var handler = new Handler((_, _) => { sent++; return Task.FromResult(Reply()); });
            using var http = new HttpClient(handler);
            var client = Client(http, spacing: 200);
            await client.GetAsync(Url);
            var allowed = true;
            var write = client.PatchOnceAsync(Url, new System.Text.Json.Nodes.JsonObject(), () => { checks++; return allowed; });
            Check(checks == 0 && !write.IsCompleted, "beforeSend ran before pacing");
            allowed = false;
            try { await write; throw new Exception("Stale write was sent"); }
            catch (AdoRequestSkippedException) { }
            Check(checks == 1 && sent == 1, "Fresh send check was not honored");
            await client.GetAsync(Url);
            using var cancel = new CancellationTokenSource();
            var waiting = client.GetAsync(Url, cancel.Token);
            cancel.Cancel();
            try { await waiting; throw new Exception("Cancelled paced request was sent"); }
            catch (OperationCanceledException) { }
            await client.GetAsync(Url);
            Check(sent == 3, "Cancellation dispatched or leaked the shared admission lock");
        });
    }

    sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Check(request.RequestUri!.AbsoluteUri == Url, "Offline handler received a different network scope");
            return send(request, ct);
        }
    }
}
