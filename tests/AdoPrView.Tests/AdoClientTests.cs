using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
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
        foreach (var text in new[] { false, true })
            await test($"ADO pacing observes headers before a slow buffered body (text={text})", async () =>
            {
                var clock = Stopwatch.StartNew();
                var times = new List<TimeSpan>();
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var body = new Body(async (stream, ct) =>
                {
                    await release.Task.WaitAsync(ct);
                    await stream.WriteAsync("{}"u8.ToArray(), ct);
                });
                using var handler = new Handler((_, _) =>
                {
                    times.Add(clock.Elapsed);
                    var reply = Reply(retry: times.Count == 1 ? new(TimeSpan.FromMilliseconds(250)) : null);
                    if (times.Count == 1) reply.Content = body;
                    return Task.FromResult(reply);
                });
                using var http = new HttpClient(handler);
                var client = Client(http);
                Task first = text ? client.GetTextAsync(Url) : client.GetAsync(Url);
                try
                {
                    await body.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
                    await client.GetAsync(Url).WaitAsync(TimeSpan.FromSeconds(2));
                    Check(!first.IsCompleted && times.Count == 2 && times[1] - times[0] >= TimeSpan.FromMilliseconds(250),
                        "Shared cooldown waited for the body, was ignored, or serialized response waits");
                }
                finally { release.TrySetResult(); await first; }
                Check(body.Disposed, "Buffered response content leaked");
            });

        foreach (var text in new[] { false, true })
        foreach (var cancelled in new[] { false, true })
            await test($"ADO pacing preserves headers plus stalled body deadline and disposal (text={text}, cancelled={cancelled})", async () =>
            {
                var clock = new TimeoutClock();
                var headers = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
                var bodyToken = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
                var body = new Body((_, ct) =>
                {
                    bodyToken.SetResult(ct);
                    return Task.Delay(Timeout.InfiniteTimeSpan, ct);
                });
                using var handler = new Handler((_, ct) => headers.Task.WaitAsync(ct));
                using var http = new HttpClient(handler) { Timeout = TimeSpan.FromHours(1) };
                using var cancel = new CancellationTokenSource();
                var client = new AdoClient(http, _ => Task.FromResult(new AuthenticationHeaderValue("Bearer", "offline")), timeoutTime: clock);
                Task first = text ? client.GetTextAsync(Url, cancel.Token) : client.GetAsync(Url, cancel.Token);
                try
                {
                    clock.Advance(TimeSpan.FromMinutes(40));
                    headers.SetResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = body });
                    var ct = await bodyToken.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    clock.Advance(TimeSpan.FromMinutes(19));
                    Check(!ct.IsCancellationRequested && !first.IsCompleted, "Request expired before its original deadline");
                    if (cancelled) cancel.Cancel();
                    else clock.Advance(TimeSpan.FromMinutes(1));
                    Check(ct.IsCancellationRequested, cancelled
                        ? "Caller cancellation did not reach the stalled body"
                        : "Body timeout was restarted after headers instead of expiring at the dispatch deadline");
                    try { await first.WaitAsync(TimeSpan.FromSeconds(10)); throw new Exception("Stalled response completed without cancellation"); }
                    catch (OperationCanceledException ex)
                    {
                        Check(cancelled ? ex.InnerException is not TimeoutException : ex.InnerException is TimeoutException,
                            "User cancellation and HTTP timeout were confused");
                    }
                    Check(body.Disposed, "Stalled response content leaked after cancellation");
                }
                finally { cancel.Cancel(); }
            });

        await test("ADO pacing system timeout cancels and disposes a stalled body", async () =>
        {
            var body = new Body((_, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct));
            using var handler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = body }));
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(500) };
            using var cancel = new CancellationTokenSource();
            var client = Client(http);
            try { await client.GetTextAsync(Url, cancel.Token).WaitAsync(TimeSpan.FromSeconds(10)); throw new Exception("Stalled response completed"); }
            catch (OperationCanceledException ex) { Check(ex.InnerException is TimeoutException, "HTTP timeout was not reported"); }
            finally { cancel.Cancel(); }
            Check(body.Disposed, "System timeout leaked response content");
        });

        await test("ADO pacing keeps bounded streaming header-only timeout and once-only response disposal", async () =>
        {
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var body = new Body(async (stream, ct) =>
            {
                await release.Task.WaitAsync(ct);
                await stream.WriteAsync("{}"u8.ToArray(), ct);
            });
            var onceBody = new Body((_, _) => throw new Exception("Once-only body was buffered"));
            using var handler = new Handler((req, _) => Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK) { Content = req.Method == HttpMethod.Get ? body : onceBody }));
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(80) };
            var client = Client(http);
            var streaming = client.GetBoundedJsonAsync(Url, 100, default);
            await body.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await Task.Delay(150);
            Check(!streaming.IsCompleted, "Streaming body inherited buffered HTTP timeout");
            release.SetResult();
            await streaming;
            Check(body.Disposed, "Streaming response content leaked");
            await client.PatchOnceAsync(Url, new JsonObject());
            Check(onceBody.Disposed && !onceBody.Started.Task.IsCompleted, "Once-only response body was read or leaked");
        });

        await test("ADO pacing buffered body still honors the configured response size limit", async () =>
        {
            var body = new Body(async (stream, ct) => await stream.WriteAsync(new byte[64], ct));
            using var handler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = body }));
            using var http = new HttpClient(handler) { MaxResponseContentBufferSize = 32 };
            var client = Client(http);
            try
            {
                await client.GetTextAsync(Url);
                throw new Exception("Oversized body unexpectedly buffered");
            }
            catch (HttpRequestException) { }
            Check(body.Disposed, "Oversized response content leaked");
        });

        await test("ADO pacing spaces from slow synchronous handler startup without waiting for responses", async () =>
        {
            var clock = Stopwatch.StartNew();
            var times = new List<TimeSpan>();
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var handler = new Handler(async (_, ct) =>
            {
                if (times.Count == 0) Thread.Sleep(45);
                times.Add(clock.Elapsed);
                if (times.Count == 3) release.SetResult();
                await release.Task.WaitAsync(ct);
                return Reply();
            });
            using var http = new HttpClient(handler);
            var client = Client(http);
            await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => client.GetAsync(Url))).WaitAsync(TimeSpan.FromSeconds(3));
            Check(times.Zip(times.Skip(1), (a, b) => b - a).All(gap => gap >= TimeSpan.FromMilliseconds(20)),
                "Synchronous send startup consumed the next dispatch slot");
        });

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
            Check(times.Zip(times.Skip(1), (a, b) => b - a).All(gap => gap >= TimeSpan.FromMilliseconds(20)),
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
            Check(times.Count == 2 && times[1] - times[0] >= TimeSpan.FromMilliseconds(20),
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
            Check(times.Skip(1).Zip(times.Skip(2), (a, b) => b - a).All(gap => gap >= TimeSpan.FromMilliseconds(20)),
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
                times[2] - times[1] >= TimeSpan.FromMilliseconds(20), "429 did not share one paced cooldown");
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

    sealed class TimeoutClock : TimeProvider
    {
        readonly object _gate = new();
        readonly List<Timer> _timers = [];
        TimeSpan _now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Timer(this, callback, state);
            lock (_gate) _timers.Add(timer);
            timer.Change(dueTime, period);
            return timer;
        }

        public void Advance(TimeSpan elapsed)
        {
            Timer[] due;
            lock (_gate)
            {
                _now += elapsed;
                due = _timers.Where(timer => timer.Due <= _now).ToArray();
                foreach (var timer in due) timer.Due = TimeSpan.MaxValue;
            }
            foreach (var timer in due) timer.Fire();
        }

        sealed class Timer(TimeoutClock clock, TimerCallback callback, object? state) : ITimer
        {
            public TimeSpan Due = TimeSpan.MaxValue;
            bool _disposed;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Check(period == Timeout.InfiniteTimeSpan, "Timeout fixture only supports one-shot timers");
                lock (clock._gate)
                {
                    if (_disposed) return false;
                    Due = dueTime == Timeout.InfiniteTimeSpan ? TimeSpan.MaxValue : clock._now + dueTime;
                    return true;
                }
            }

            public void Fire() => callback(state);
            public void Dispose()
            {
                lock (clock._gate) { _disposed = true; Due = TimeSpan.MaxValue; }
            }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Check(request.RequestUri!.AbsoluteUri == Url, "Offline handler received a different network scope");
            return send(request, ct);
        }
    }

    sealed class Body(Func<Stream, CancellationToken, Task> write) : HttpContent
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Disposed;
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, default);
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
        {
            Started.TrySetResult();
            return write(stream, ct);
        }
        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
    }
}
