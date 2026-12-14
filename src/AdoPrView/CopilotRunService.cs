using System.Diagnostics;
using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AdoPrView;

public sealed record CopilotRunRequest(
    string Key, int Id, string Title, string Org, string Project, string Repo, string RepoId,
    string SourceRef, string SourceCommit, string Prompt, string? Distro = null, string? Directory = null,
    bool PushToSource = false)
{
    public string PrKey => Key;
    public int PrId => Id;
    public string Organization => Org;
    public string Repository => Repo;
    public string? WslPath => Directory;
    public string? WslDistribution => Distro;
    public string? AdditionalInstructions { get; init; }
    public string? NativeCopilotPath { get; init; }
    public string Backend { get; init; } = "windows-native";
}

public sealed record CopilotRunState(
    string RunId, CopilotRunRequest Request, string Status, string Output, int? ExitCode, string? Error,
    string? Distribution, string? SourcePath, string? WorktreePath, string WorktreeStatus,
    DateTimeOffset StartedAt, DateTimeOffset? FinishedAt)
{
    public string Key => Request.Key;
    public int Id => Request.Id;
    public string Title => Request.Title;
    public string Repo => Request.Repo;
    public string PrKey => Request.PrKey;
    public int PrId => Request.PrId;
    public bool IsActive => Status is "preparing" or "running" or "recovering" or "cancelling";
    public string PermissionNotice => CopilotRunService.Notice(Request, Backend);
    public string Message => Error ?? (Status == "completed" ? "Copilot exited; inspect changes and validate the fix." : PermissionNotice);
    public string? Distro => Distribution;
    public string? SourceDirectory => SourcePath;
    public bool WorktreeRetained => WorktreePath is not null && WorktreeStatus != "removed-clean";
    public string? SessionId { get; init; }
    public int ResumeAttempts { get; init; }
    public string? LogPath { get; init; }
    public long OutputOffset { get; init; }
    public long Revision { get; init; }
    public bool MayBeRunning { get; init; }
    public string? PreparationLogPath { get; init; }
    public string Backend { get; init; } = "legacy-wsl";
    public string SupervisorDeployment { get; init; } = "legacy-app-host";
}

public sealed record CopilotProcessRequest(
    string Operation, string? Distribution, string Script, IReadOnlyList<string> Arguments, string? StandardInput = null);

public sealed record CopilotProcessResult(int ExitCode, string StandardOutput, string StandardError);

public interface ICopilotRunTransport
{
    Task<CopilotProcessResult> ExecuteAsync(CopilotProcessRequest request, Action<string>? stdout,
        Action<string>? stderr, CancellationToken cancellationToken);
}

/// <summary>Owns only recorded tasks and isolated worktrees created by this application.</summary>
public sealed partial class CopilotRunService : IAsyncDisposable
{
    // UTF-16 storage is bounded to 256 KiB per snapshot.
    public const int MaxOutputCharacters = 128 * 1024;
    public const string HeadlessNotice =
        "Inline Copilot is non-interactive: it cannot show permission or sign-in dialogs. " +
        "Each deliberate Fix PR run uses --yolo to allow tools, paths and URLs without confirmation; " +
        "global Copilot settings are unchanged. Work starts in the isolated PR worktree, but this is not a filesystem sandbox. " +
        "Existing push/merge command denies and the prompt's no-approval/policy-bypass boundaries remain. " +
        "Authenticate with the native Windows Copilot CLI first if needed. " +
        "A zero exit code means the run ended, not that the PR fix was verified.";
    public const string PushNotice =
        "Inline Copilot is non-interactive: it cannot show permission or sign-in dialogs. " +
        "Each deliberate Fix PR run uses --yolo to allow tools, paths and URLs without confirmation; " +
        "global Copilot settings are unchanged. Work starts in the isolated PR worktree, but this is not a filesystem sandbox. " +
        "This run may commit validated fixes and ordinary-push them to the PR's captured source branch; git push is not denied, " +
        "so that branch-only/no-force limit is a prompt instruction, not app-enforced. " +
        "Merge and PR-update command denies and the prompt's no-approval/policy-bypass boundaries remain. " +
        "Authenticate with the native Windows Copilot CLI first if needed. " +
        "A zero exit code means the run ended, not that the PR fix was verified or published.";
    public static string Notice(CopilotRunRequest request, string? backend = null)
    {
        var notice = request.PushToSource ? PushNotice : HeadlessNotice;
        return backend is "legacy-wsl" or "wsl" ? notice.Replace("native Windows Copilot CLI",
            "configured WSL Copilot CLI", StringComparison.Ordinal) : notice;
    }

    static string ShellQuote(string value) => "'" + value.Replace("'", "'\\''") + "'";

    internal static string AppendAdditionalInstructions(string prompt, string? additional) =>
        string.IsNullOrWhiteSpace(additional) ? prompt : prompt + "\n## Additional instructions\n" + additional;

    internal static void ValidatePrompt(string prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt) || prompt.Length > 1024 * 1024 || prompt.Contains('\0'))
            throw new InvalidOperationException("The fix prompt is empty, contains NUL, or exceeds 1 MiB.");
    }

    /// <summary>Exact remote/ref appended to a new run's prompt after the WSL remote was verified.</summary>
    internal static string PublishInstructions(CopilotRunRequest r, string remote, string? pushHash) => r.PushToSource
        ? "\n## Verified publish target for this run\n" +
          $"Before launch, Git remote {ShellQuote(remote)} in this checkout was verified: its fetch URL and every effective push URL (git remote get-url --push --all, including pushurl and pushInsteadOf rewrites) point to this PR's repository. " +
          $"ADO reported source ref {r.SourceRef} at {r.SourceCommit.ToLowerInvariant()} when this run started. " +
          $"After every gate above passes, publish only with: [ \"$(git remote get-url --push --all {ShellQuote(remote)} | sha256sum)\" = {ShellQuote(pushHash + "  -")} ] && git push --no-follow-tags --recurse-submodules=check {ShellQuote(remote)} {ShellQuote("HEAD:" + r.SourceRef)} " +
          $"and verify with: git ls-remote {ShellQuote(remote)} {ShellQuote(r.SourceRef)} plus a fresh GET of this PR. " +
          "The bracketed check re-verifies immediately before pushing that the remote's effective push destinations are exactly the verified ones; if it fails, nothing is pushed: report publication blocked, preserve the work and do not edit Git configuration. " +
          "--no-follow-tags keeps a push.followTags setting from also publishing tags. " +
          "--recurse-submodules=check makes Git refuse the push if the pushed commits reference submodule commits that are not already published, instead of pushing other repositories; if it refuses, publication is blocked pending separate authority: keep the work, do not push any submodule and do not report completion. Because every push destination was verified to be this PR's repository, the read-back checks the intended destination. " +
          "The dashboard does not enforce this ref restriction; follow it exactly.\n"
        : "\n## Publication for this run\nThis run is not authorized to push (git push is denied). Report any commits as unpublished local work.\n";

    readonly object gate = new();
    readonly object notificationGate = new();
    readonly ICopilotRunTransport transport;
    readonly bool nativeNewRuns;
    readonly DurableStore? store;
    readonly Dictionary<string, Entry> runs = new(StringComparer.Ordinal);
    readonly HashSet<string> activePrs = new(StringComparer.OrdinalIgnoreCase);
    readonly Timer notifications;
    bool disposed, stopping;
    Task? disposal;
    internal Action? BeforeRunRegistration { get; set; }

    public CopilotRunService(ICopilotRunTransport? transport = null, string? stateDirectory = null)
    {
        this.transport = transport ?? new WslCopilotRunTransport();
        nativeNewRuns = transport is null;
        if (stateDirectory is not null || transport is null)
            store = new DurableStore(stateDirectory ?? Path.Combine(SettingsStore.Dir, "CopilotRuns"));
        notifications = new Timer(_ => FlushNotifications(), null, 100, 100);
    }

    public event Action<CopilotRunState>? Changed;
    public IReadOnlyList<CopilotRunState> Runs => List();

    public Task<CopilotRunState> StartAsync(CopilotRunRequest request) => Task.Run(() => Start(request));

    public CopilotRunState Start(CopilotRunRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Backend is not ("windows-native" or "wsl"))
            throw new InvalidOperationException("Choose Windows or WSL in Settings > Copilot Fix; no backend fallback is used.");
        var native = nativeNewRuns && request.Backend == "windows-native";
        var backend = native ? "windows-native" : request.Backend == "wsl" ? "wsl" : "legacy-wsl";
        Validate(request, native);
        Entry entry;
        CopilotRunState initial;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed || stopping, this);
            if (activePrs.Contains(PrIdentity(request)))
                throw new InvalidOperationException("A Copilot run for this PR is already active or its stop could not be confirmed.");
            var id = Guid.NewGuid().ToString("N");
            entry = new(new(id, request, "preparing", Notice(request, backend) + "\n", null, null,
                null, null, null, "not-created", DateTimeOffset.UtcNow, null)
                { SessionId = Guid.NewGuid().ToString(), Backend = backend });
            activePrs.Add(PrIdentity(request));
        }
        try
        {
            if (store is not null) entry.DriverLease = store.Reserve(Save(entry), PrIdentity);
            BeforeRunRegistration?.Invoke();
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed || stopping, this);
                initial = entry.State;
                runs.Add(entry.State.RunId, entry);
                // Schedule outside the caller's UI turn; even fake transports may complete synchronously.
                entry.Completion = Task.Run(() => native ? ExecuteNativeAsync(entry) : ExecuteAsync(entry));
            }
        }
        catch
        {
            try
            {
                if (entry.DriverLease is not null)
                {
                    var abandoned = entry.State with { Status = "cancelled", MayBeRunning = false,
                        FinishedAt = DateTimeOffset.UtcNow, Error = "Startup was abandoned before a task was launched." };
                    store!.Write(Save(entry, abandoned));
                    lock (gate) entry.State = abandoned;
                }
            }
            finally
            {
                entry.DriverLease?.Dispose();
                lock (gate) activePrs.Remove(PrIdentity(request));
            }
            throw;
        }
        return initial;
    }

    public CopilotRunState? Get(string runId)
    {
        lock (gate)
        {
            if (!runs.TryGetValue(runId, out var entry)) return null;
            CaptureOutput(entry);
            return entry.State;
        }
    }

    public IReadOnlyList<CopilotRunState> List()
    {
        lock (gate)
        {
            foreach (var e in runs.Values) CaptureOutput(e);
            return runs.Values.Select(e => e.State).OrderByDescending(s => s.StartedAt).ToArray();
        }
    }

    public Task<CopilotRunState?> CancelAsync(string runId)
    {
        lock (gate)
        {
            if (!runs.TryGetValue(runId, out var entry)) return Task.FromResult<CopilotRunState?>(null);
            if (entry.StopWork is null || entry.StopWork.IsCompleted)
                entry.StopWork = Task.Run(() => CancelCoreAsync(runId));
            return entry.StopWork;
        }
    }

    async Task<CopilotRunState?> CancelCoreAsync(string runId)
    {
        Entry? entry;
        lock (gate)
        {
            if (!runs.TryGetValue(runId, out entry)) return null;
            if (entry.Completion.IsCompleted && entry.State.Status is "completed" or "failed" or "cancelled" &&
                !entry.State.MayBeRunning && !entry.UncertainStop &&
                (!entry.LaunchIntent || entry.TaskConfirmedStopped))
                return entry.State;
        }
        // Signal first: neither durable IO nor output/notification locks may delay transport cancellation.
        var wasActive = entry.State.IsActive;
        if (wasActive || entry.State.MayBeRunning || entry.State.Status == "needs-attention" ||
            !entry.Completion.IsCompleted)
            SignalCancellation(entry, entry.Cancellation);
        Update(entry, s => s.IsActive ? s with { Status = "cancelling" } : s);
        if (store is not null) store.RequestCancel(runId);
        await entry.Completion.ConfigureAwait(false);
        if (entry.State.Backend == "windows-native")
        {
            if (entry.State.MayBeRunning || entry.UncertainStop || entry.State.Status == "needs-attention")
                await RetryNativeStopAsync(entry).ConfigureAwait(false);
            return Get(runId);
        }
        if (store is not null && !wasActive && (entry.State.Status == "needs-attention" || entry.State.MayBeRunning || entry.UncertainStop))
        {
            entry.DriverLease ??= store.TryLease(entry.State.RunId);
            if (entry.DriverLease is null)
                throw new InvalidOperationException("Another dashboard is controlling this run; its reservation cannot be released yet.");
            try
            {
                var latest = store.Load().Select(v => v.Saved).SingleOrDefault(v => v?.State.RunId == runId)
                    ?? throw new RunSetupException("The saved run record is unreadable. Its reservation and work are preserved.");
                entry.Environment = latest.Environment;
                entry.RunDirectory = latest.RunDirectory;
                entry.LaunchIntent = latest.LaunchIntent;
                entry.TaskConfirmedStopped = latest.TaskConfirmedStopped;
                entry.TaskIdentity = latest.TaskIdentity;
                Update(entry, s => latest.State with { Request = s.Request, Output = s.Output, OutputOffset = s.OutputOffset });
                if ((latest.State.Status is "completed" or "cancelled" or "failed") && !latest.State.MayBeRunning &&
                    (!latest.LaunchIntent || latest.TaskConfirmedStopped))
                {
                    lock (gate) activePrs.Remove(PrIdentity(entry.State.Request));
                }
                else if (!latest.LaunchIntent)
                    await FinishRecoveredAsync(entry, "cancelled", null).ConfigureAwait(false);
                else
                {
                    if (entry.Environment is null) throw new RunSetupException("A verified saved WSL environment is required to cancel this task.");
                    var ownership = await VerifyRunAsync(entry).ConfigureAwait(false);
                    var task = ReadOwnedTask(entry, await InvokeRun("status", entry.Environment, StatusScript,
                        [entry.Environment.Bgtask, entry.TaskName]).ConfigureAwait(false));
                    var code = task.ExitCode;
                    if (task.Status == "running") code = await StopRecoveredAsync(entry).ConfigureAwait(false);
                    else if (task.Status is not ("exited" or "dead") || ownership[1] != "FREE")
                        throw new RunSetupException("Run liveness is uncertain; cancellation cannot safely release its reservation.");
                    await FinishRecoveredAsync(entry, "cancelled", code).ConfigureAwait(false);
                }
                if (!entry.State.MayBeRunning && (!entry.LaunchIntent || entry.TaskConfirmedStopped))
                    lock (gate) entry.UncertainStop = false;
            }
            catch (Exception ex)
            {
                var message = ex is RunSetupException ? ex.Message : "Cancellation could not be verified. Work and its reservation are preserved.";
                RecoveryBlocked(entry, message);
                throw new InvalidOperationException(message);
            }
            finally { entry.DriverLease.Dispose(); entry.DriverLease = null; }
        }
        return Get(runId);
    }

    public Task<CopilotRunState?> CancelAsync(string key, string runId)
    {
        lock (gate)
            if (!runs.TryGetValue(runId, out var e) || !string.Equals(e.State.Key, key, StringComparison.Ordinal))
                throw new InvalidOperationException("The selected PR/run no longer matches this stop request.");
        return CancelAsync(runId);
    }

    public async Task<IReadOnlyList<CopilotRunState>> StopAllAsync()
    {
        Entry[] pending;
        lock (gate)
        {
            if (disposed) return runs.Values.Select(e => e.State).ToArray();
            pending = runs.Values.Where(e => e.State.IsActive || e.UncertainStop || e.State.MayBeRunning).ToArray();
        }
        foreach (var e in pending.Where(e => e.State.IsActive || e.State.MayBeRunning)) SignalCancellation(e, e.Cancellation);
        await Task.WhenAll(pending.Select(e => e.Completion)).ConfigureAwait(false);
        foreach (var e in pending.Where(e => e.UncertainStop || e.State.MayBeRunning))
        {
            try
            {
                if (store is not null)
                {
                    var stopped = await CancelAsync(e.State.RunId).ConfigureAwait(false);
                    if (stopped is null || stopped.MayBeRunning || stopped.Status is not ("completed" or "cancelled" or "failed"))
                        throw new RunSetupException("The owned task stop could not be confirmed.");
                    lock (gate) e.UncertainStop = false;
                    continue;
                }
                var env = e.Environment!;
                var result = await InvokeRun("stop", env, StopScript, [env.Bgtask, e.TaskName]).ConfigureAwait(false);
                RequireSuccess(result, "The owned task stop could not be confirmed.");
                var status = await InvokeRun("status", env, StatusScript, [env.Bgtask, e.TaskName]).ConfigureAwait(false);
                var code = ReadExitCode(status);
                lock (gate)
                {
                    e.UncertainStop = false;
                    e.TaskConfirmedStopped = true;
                    e.State = e.State with
                    {
                        Status = "cancelled", ExitCode = code, Error = "Owned task stopped after retry. Its worktree is retained.",
                        FinishedAt = DateTimeOffset.UtcNow, MayBeRunning = false, Revision = e.State.Revision + 1
                    };
                    activePrs.Remove(PrIdentity(e.State.Request));
                    e.Dirty = true;
                }
            }
            catch { /* Retain the reservation and refuse successful application shutdown. */ }
        }
        FlushNotifications();
        lock (gate)
            if (runs.Values.Any(e => e.UncertainStop || e.State.MayBeRunning))
                throw new InvalidOperationException("An owned Copilot task could not be confirmed stopped. Keep the app open, inspect its run diagnostic and retry shutdown.");
        return List();
    }

    public ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (disposed) return ValueTask.CompletedTask;
            stopping = true;
            if (disposal is null || disposal.IsFaulted) disposal = Task.Run(DisposeCoreAsync);
            return new(disposal);
        }
    }

    async Task DisposeCoreAsync()
    {
        Entry[] pending;
        lock (gate)
        {
            pending = runs.Values.ToArray();
            foreach (var e in pending) e.Detaching = true;
        }
        foreach (var e in pending) SignalCancellation(e, e.DetachCancellation);
        await Task.WhenAll(pending.Select(e => e.Completion)).ConfigureAwait(false);
        await notifications.DisposeAsync().ConfigureAwait(false);
        lock (gate)
        {
            disposed = true;
            foreach (var e in runs.Values)
            {
                e.DriverLease?.Dispose();
                e.Cancellation.Dispose();
                e.DetachCancellation.Dispose();
            }
        }
    }

    static string PrIdentity(CopilotRunRequest r) =>
        string.Join("\0", r.Organization, r.Project, r.Repository, r.PrId.ToString(System.Globalization.CultureInfo.InvariantCulture));

    static void Validate(CopilotRunRequest r, bool native = false)
    {
        ArgumentNullException.ThrowIfNull(r);
        if (r.PrId <= 0 || string.IsNullOrWhiteSpace(r.PrKey) || string.IsNullOrWhiteSpace(r.Organization) ||
            string.IsNullOrWhiteSpace(r.Project) || string.IsNullOrWhiteSpace(r.Repository) || string.IsNullOrWhiteSpace(r.Prompt))
            throw new InvalidOperationException("The selected PR identity and fix prompt are required.");
        ValidatePrompt(AppendAdditionalInstructions(r.Prompt, r.AdditionalInstructions));
        if (!Regex.IsMatch(r.SourceCommit ?? "", @"\A(?:[0-9a-fA-F]{40}|[0-9a-fA-F]{64})\z") ||
            !(r.SourceRef ?? "").StartsWith("refs/heads/", StringComparison.Ordinal))
            throw new InvalidOperationException("A fresh PR source branch ref and exact source commit are required before launching.");
        if (native)
        {
            foreach (var value in new[] { r.PrKey, r.Organization, r.Project, r.Repository, r.SourceRef, r.Directory, r.NativeCopilotPath })
                if (value is not null && (value.Contains('\0') || value.Any(c => c is '\r' or '\n')))
                    throw new InvalidOperationException("PR identity and Windows paths cannot contain control characters.");
            if (string.IsNullOrWhiteSpace(r.Directory) || !Path.IsPathFullyQualified(r.Directory) ||
                r.Directory.StartsWith(@"\\", StringComparison.Ordinal))
                throw new InvalidOperationException("Configure an absolute local Windows repository directory in Settings > Copilot Fix for this PR; no WSL fallback is used.");
            return;
        }
        foreach (var value in new[] { r.PrKey, r.Organization, r.Project, r.Repository, r.SourceRef, r.WslPath, r.WslDistribution })
            if (value is not null && (value.Contains('\0') || value.Any(c => c is '\r' or '\n')))
                throw new InvalidOperationException("PR identity and WSL settings cannot contain control characters.");
        if (r.Backend == "wsl" && (string.IsNullOrWhiteSpace(r.WslPath) || !r.WslPath.StartsWith('/') ||
            string.IsNullOrWhiteSpace(r.WslDistribution) || r.WslDistribution.StartsWith('-')))
            throw new InvalidOperationException("WSL Fix requires an explicit installed distro and absolute Linux repository path in Settings > Copilot Fix; no directory or distro is inferred.");
        if (string.IsNullOrWhiteSpace(r.WslPath) && !Regex.IsMatch(r.Repository, @"\A[a-zA-Z0-9][a-zA-Z0-9._-]*\z"))
            throw new InvalidOperationException("Configure an explicit WSL path for this repository.");
        if (!string.IsNullOrWhiteSpace(r.WslPath) && !(r.WslPath.StartsWith('/') || r.WslPath == "~" || r.WslPath.StartsWith("~/", StringComparison.Ordinal)))
            throw new InvalidOperationException("The WSL repository path must be absolute or start with ~/.");
    }

    async Task ExecuteAsync(Entry e)
    {
        var r = e.State.Request;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(e.Cancellation.Token, e.DetachCancellation.Token);
        var token = lifetime.Token;
        EnvironmentInfo? env = null;
        var launchAttempted = false;
        var finalStatus = "failed";
        string? error = null;
        int? exitCode = null;
        try
        {
            var probe = await Invoke("preflight", r.WslDistribution, PreflightScript,
                [r.WslPath ?? "", r.Repository], token: token).ConfigureAwait(false);
            RequirePreflightSuccess(probe);
            env = ParseEnvironment(probe.StandardOutput, r);
            if (r.Backend == "wsl" && env.Distribution != r.Distro)
                throw new RunSetupException("WSL preflight did not return the explicitly selected distro. No task was launched and no default distro was substituted.");
            e.Environment = env;
            e.RunDirectory = env.Home + "/.local/state/ado-prview/runs/" + e.State.RunId;
            Update(e, s => s with { Distribution = env.Distribution, SourcePath = env.Root,
                PreparationLogPath = e.RunDirectory + "/prepare.stderr" });
            CheckCli(env.Help);
            token.ThrowIfCancellationRequested();
            var prepared = await InvokeRun("prepare", env, PrepareScript,
                [env.Root, env.CommonDirectory, env.Remote, env.RemoteHash, r.SourceRef, r.SourceCommit.ToLowerInvariant(),
                    e.State.RunId, r.PrId.ToString(System.Globalization.CultureInfo.InvariantCulture), e.OwnershipToken, e.State.SessionId!,
                    r.PushToSource ? env.PushHash! : ""],
                token: CancellationToken.None).ConfigureAwait(false);
            // Prepare is intentionally not interrupted halfway through Git metadata updates.
            var fields = ProtocolFields(prepared.StandardOutput);
            var expectedRun = env.Home + "/.local/state/ado-prview/runs/" + e.State.RunId;
            var verifiedReceipt = fields.Length == 3 && fields[0] == "WORKTREE" &&
                fields[1] == expectedRun && fields[2] == expectedRun + "/worktree";
            if (verifiedReceipt)
            {
                e.RunDirectory = fields[1];
                Update(e, s => s with { WorktreePath = fields[2], WorktreeStatus = "created" });
            }
            RequirePrepareSuccess(prepared);
            if (!verifiedReceipt)
                throw new RunSetupException("WSL returned an invalid worktree receipt; no Copilot task was launched.");
            token.ThrowIfCancellationRequested();
            var fullPrompt = AppendAdditionalInstructions(r.Prompt + PublishInstructions(r, env.Remote, env.PushHash), r.AdditionalInstructions);
            if (fullPrompt.Length > 1024 * 1024) throw new RunSetupException("The complete fix prompt exceeds 1 MiB; shorten its instructions before retrying.");
            var staged = await InvokeRun("stage-prompt", env, StagePromptScript,
                [e.RunDirectory], fullPrompt, token: token).ConfigureAwait(false);
            RequireSuccess(staged, "Could not securely stage the prompt in the app-owned run directory.");
            token.ThrowIfCancellationRequested();
            Append(e, "\nStarting isolated worktree run. Interactive approvals are not available.\n", false);
            launchAttempted = true;
            e.LaunchIntent = true;
            Update(e, s => s with { MayBeRunning = true });
            var launched = await InvokeRun("launch", env, LaunchScript,
                LaunchArguments(e, resume: false),
                token: CancellationToken.None).ConfigureAwait(false);
            RequireSuccess(launched, "The managed WSL task could not be launched; the worktree is retained.");
            Update(e, s => s with { Status = "running", WorktreeStatus = "in-use" });
            if (store is not null)
            {
                var task = ReadOwnedTask(e, await InvokeRun("status", env, StatusScript, [env.Bgtask, e.TaskName],
                    token: token).ConfigureAwait(false));
                e.TaskIdentity = task.Id;
                Update(e, s => s with { LogPath = task.Log });
            }
            token.ThrowIfCancellationRequested();
            var followed = await FollowAsync(e, token).ConfigureAwait(false);
            exitCode = await WaitForExitAsync(e, followed, token).ConfigureAwait(false);
            e.TaskConfirmedStopped = true;
            finalStatus = exitCode == 0 ? "completed" : "failed";
            if (store?.IsCancelled(e.State.RunId) == true) finalStatus = "cancelled";
            if (exitCode != 0) error = $"Copilot exited with code {exitCode}. Inspect the output; no verified fix is claimed.";
        }
        catch (OperationCanceledException) when (e.Detaching)
        {
            error = "Dashboard detached; the supervised job is not cancelled. Startup will reconcile its actual state.";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            finalStatus = "cancelled";
            error = "Run cancelled. Any created worktree is retained for inspection.";
        }
        catch (Exception ex)
        {
            // Never forward process exceptions, stderr, URLs, environment or argv into UI diagnostics.
            error = ex switch
            {
                RunSetupException => ex.Message,
                Win32Exception native => $"The WSL command could not start (Windows error {native.NativeErrorCode}). Check WSL installation and the configured distribution. " +
                    (launchAttempted ? "The owned task's status must be checked before retrying." : "No Copilot task was launched."),
                _ => "The WSL run failed. Check WSL availability and the configured CLI tools."
            };
        }
        finally
        {
            if (e.Detaching)
            {
                Persist(e);
            }
            else
            {
            if (launchAttempted && !e.TaskConfirmedStopped && env is not null && e.Cancellation.IsCancellationRequested)
            {
                try
                {
                    if (store is not null) await StopRecoveredAsync(e).ConfigureAwait(false);
                    else
                    {
                    var stopped = await InvokeRun("stop", env, StopScript, [env.Bgtask, e.TaskName],
                        token: CancellationToken.None).ConfigureAwait(false);
                    RequireSuccess(stopped, "The owned task stop could not be confirmed.");
                    }
                    var status = await InvokeRun("status", env, StatusScript, [env.Bgtask, e.TaskName],
                        token: CancellationToken.None).ConfigureAwait(false);
                    exitCode = ReadExitCode(status);
                    e.TaskConfirmedStopped = true;
                }
                catch
                {
                    e.UncertainStop = true;
                    finalStatus = "failed";
                    error = $"Could not confirm the owned task stopped. In the configured WSL distro run `bgtask status {e.TaskName}`; " +
                        "its worktree and same-PR reservation are retained. No unrelated process was stopped.";
                }
            }
            if (launchAttempted && !e.TaskConfirmedStopped)
            {
                e.UncertainStop = true;
                finalStatus = "needs-attention";
                error ??= "Task liveness is uncertain; its worktree and PR reservation are preserved for startup reconciliation.";
            }
            Update(e, s => s with { Status = finalStatus, ExitCode = exitCode, Error = error,
                MayBeRunning = launchAttempted && !e.TaskConfirmedStopped,
                FinishedAt = launchAttempted && !e.TaskConfirmedStopped ? null : DateTimeOffset.UtcNow });
            // Terminal completion is durable before cleanup; a cleanup failure must never become a resumable run.
            if (env is not null && e.RunDirectory is not null)
            {
                try
                {
                    // This removes only the private prompt, not the worktree or user files.
                    var discarded = await InvokeRun("discard-prompt", env, DiscardPromptScript, [e.RunDirectory],
                        token: CancellationToken.None).ConfigureAwait(false);
                    RequireSuccess(discarded, "Private prompt cleanup could not be confirmed.");
                    if (finalStatus == "completed" && e.TaskConfirmedStopped)
                    {
                        token.ThrowIfCancellationRequested();
                        var cleaned = await InvokeRun("cleanup", env, CleanupScript, CleanupArguments(e),
                            token: token).ConfigureAwait(false);
                        var disposition = ProtocolFields(cleaned.StandardOutput);
                        Update(e, s => s with
                        {
                            WorktreeStatus = cleaned.ExitCode == 0 && disposition.FirstOrDefault() == "REMOVED"
                                ? "removed-clean" : "retained-changes",
                            Error = disposition.FirstOrDefault() == "REMOVED" ? null :
                                "Completed; worktree retained: " + (disposition.ElementAtOrDefault(1) ?? "safe ownership/liveness/publication could not be verified.")
                        });
                    }
                    else if (e.State.WorktreePath is not null) Update(e, s => s with { WorktreeStatus = "retained" });
                }
                catch { Update(e, s => s with { WorktreeStatus = s.WorktreePath is null ? "not-created" : "retained",
                    Error = finalStatus == "completed" ? "Completed; cleanup failed. Worktree retained; completion is not resumable." :
                        (s.Error is null ? "" : s.Error + "\n") +
                        "Private prompt cleanup could not be confirmed; the private file may remain. Any work is retained." }); }
            }
            lock (gate)
            {
                e.Dirty = true;
                if (!e.UncertainStop) activePrs.Remove(PrIdentity(r));
            }
            FlushNotifications();
            e.DriverLease?.Dispose();
            e.DriverLease = null;
            }
        }
    }

    Task<CopilotProcessResult> InvokeRun(string operation, EnvironmentInfo environment, string script, IReadOnlyList<string> arguments,
        string? input = null, Action<string>? stdout = null, Action<string>? stderr = null, CancellationToken token = default,
        TimeSpan? responseLimit = null) =>
        Invoke(operation, environment.Distribution, script, arguments, input, stdout, stderr, token, responseLimit, environment);

    internal async Task<CopilotProcessResult> Invoke(string operation, string? distribution, string script, IReadOnlyList<string> arguments,
        string? input = null, Action<string>? stdout = null, Action<string>? stderr = null, CancellationToken token = default,
        TimeSpan? responseLimit = null, EnvironmentInfo? environment = null)
    {
        var source = new CancellationTokenSource();
        var cancellation = source.Token;
        var limit = responseLimit ?? (operation == "discard-prompt" ? TimeSpan.FromSeconds(2) :
            operation == "follow" ? Timeout.InfiniteTimeSpan :
            TimeSpan.FromSeconds(operation is "stop" or "status" or "verify-run" ? 10 : 125));
        var cancelGate = new object();
        Task? cancelled = null;
        Task CancelTransport()
        {
            lock (cancelGate) return cancelled ??= source.CancelAsync();
        }
        var registration = token.Register(() => _ = CancelTransport());
        var acceptingOutput = 1;
        var capturedControl = operation is "status" or "stop" or "discard-prompt" or "history" or "verify-run" ||
            environment?.XdgConfigHome is not null && operation == "follow";
        // A disconnected transport must not hold cancellation hostage or deliver late output into a detached run.
        var work = Task.Run(() => transport.ExecuteAsync(new(operation, string.IsNullOrWhiteSpace(distribution) ? null : distribution,
            (operation == "preflight" ? PreflightDiagnosticsScript + "\n" : "") +
            (capturedControl ? "set -euo pipefail\nexport NO_COLOR=1 TERM=dumb" : EnvironmentScript) + "\n" +
            CapturedTaskEnvironment(environment) + script, arguments, input),
            stdout is null ? null : text => { if (Volatile.Read(ref acceptingOutput) != 0 && !token.IsCancellationRequested && !cancellation.IsCancellationRequested) stdout(text); },
            stderr is null ? null : text => { if (Volatile.Read(ref acceptingOutput) != 0 && !token.IsCancellationRequested && !cancellation.IsCancellationRequested) stderr(text); }, cancellation));
        try { return await work.WaitAsync(limit, token).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            throw new RunSetupException($"The {operation} transport exceeded its response limit. Task liveness is unconfirmed; work and its reservation are preserved.");
        }
        finally
        {
            Volatile.Write(ref acceptingOutput, 0);
            registration.Dispose();
            if (!work.IsCompleted || token.IsCancellationRequested) _ = CancelTransport();
            // Abandoned work and callback failures are observed; neither may use a disposed source.
            _ = Task.WhenAll(work, cancelled ?? Task.CompletedTask).ContinueWith(t =>
            { _ = t.Exception; source.Dispose(); }, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    static string CapturedTaskEnvironment(EnvironmentInfo? environment)
    {
        if (environment is null) return "";
        var script = "export HOME=" + ShellQuote(environment.Home) + "\n";
        if (environment.XdgConfigHome is null) return script;
        if (!environment.XdgConfigHome.StartsWith('/') ||
            environment.BgtaskStateDirectory is null ||
            environment.BgtaskStateDirectory.Length != 0 && !environment.BgtaskStateDirectory.StartsWith('/'))
            throw new RunSetupException("The captured task registry context is invalid. Work and its reservation are preserved.");
        return script + "export XDG_CONFIG_HOME=" + ShellQuote(environment.XdgConfigHome) + "\n" +
            (environment.BgtaskStateDirectory.Length == 0 ? "unset BGTASK_STATE_DIR\n" :
                "export BGTASK_STATE_DIR=" + ShellQuote(environment.BgtaskStateDirectory) + "\n");
    }

    void SignalCancellation(Entry entry, CancellationTokenSource source)
    {
        _ = source.CancelAsync().ContinueWith(t =>
        {
            _ = t.Exception;
            Update(entry, s => s with { Error = (s.Error is null ? "" : s.Error + "\n") +
                "An output transport cancellation callback failed. Only verified owned-task status establishes whether the task stopped." });
        }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    internal static void RequirePreflightSuccess(CopilotProcessResult result)
    {
        if (result.ExitCode == 0) return;
        var stage = "WSL/environment initialization; check the configured distribution and owned environment files";
        foreach (var line in result.StandardError.Split('\n'))
        {
            var fields = line.TrimEnd('\r').Split(':');
            if (fields.Length != 3 || fields[0] != "ADOPRVIEW_PREFLIGHT" ||
                !int.TryParse(fields[2], out var code) || code != result.ExitCode) continue;
            stage = fields[1] switch
            {
                "checkout" => "checkout lookup; check the configured absolute WSL repository directory",
                "git" => "Git checkout inspection; check Git and the configured repository",
                "copilot" => "Copilot executable lookup; check WSL PATH or executable ~/.local/bin/copilot",
                "bgtask" => "bgtask executable lookup; check WSL PATH or executable ~/go/bin/bgtask",
                "flock" => "flock executable lookup; check the WSL util-linux installation",
                "setsid" => "setsid executable lookup; check the WSL util-linux installation",
                "python3" => "python3 executable lookup; check the WSL Python installation",
                "copilot-help" => "copilot --help; check that the WSL CLI and its runtime dependencies execute",
                "bgtask-help" => "bgtask --help; check that the WSL task runner executes",
                "copilot-home" => "Copilot home validation; COPILOT_HOME must be an absolute WSL path",
                "distribution" => "WSL distribution identification; WSL_DISTRO_NAME is required",
                "remotes" => "Git remote inspection; check the checkout's remote configuration",
                _ => stage
            };
        }
        // Only host-owned stage names and the exit code cross the diagnostic boundary, never raw stderr or URLs.
        throw new RunSetupException($"WSL preflight failed at {stage} (exit {result.ExitCode}). This preflight did not start a Fix task.");
    }

    internal static void RequirePrepareSuccess(CopilotProcessResult result)
    {
        if (result.ExitCode == 0) return;
        var stage = "environment or worktree preparation";
        var reason = result.ExitCode == 124 ? "The 120-second preparation limit expired; check Git connectivity and metadata lock contention." :
            "Check the configured WSL checkout, Git access and the app-owned run directory.";
        foreach (var line in result.StandardError.Split('\n'))
        {
            var fields = line.TrimEnd('\r').Split(':');
            if (fields.Length != 4 || fields[0] != "ADOPRVIEW_PREPARE" ||
                !int.TryParse(fields[3], out var code) || code != result.ExitCode) continue;
            stage = fields[1] switch
            {
                "checkout" => "checkout validation",
                "source-ref" => "source ref validation",
                "remote" => "remote identity revalidation",
                "run-directory" => "app-owned run directory creation",
                "metadata-lock" => "Git metadata lock",
                "fetch" => "PR source fetch",
                "source-commit" => "PR source commit comparison",
                "worktree" => "Git worktree creation",
                "ownership" => "worktree ownership receipt",
                _ => stage
            };
            reason = fields[2] switch
            {
                "authentication" => "Git authentication or repository access was refused. Sign in to Git in the configured WSL distribution, then retry.",
                "network" => "Git could not reach the remote. Check network, DNS, proxy and SSH host verification in the configured WSL distribution.",
                "path" => "Git or the filesystem refused a path. Check directory access, available space and path length.",
                "conflict" => "Git reported an existing branch, path or lock. Inspect it; no existing worktree or user files were removed.",
                "dependency" => "A Git helper or checkout filter could not run. Check Git LFS and required WSL executables.",
                "unsupported" => "The configured checkout or Git version does not support this WSL worktree operation. Use a Linux Git checkout and a Git version supporting worktrees; do not rewrite existing checkout metadata.",
                "source-moved" => "The PR source ref no longer matches the captured commit. Refresh the PR and retry.",
                "remote-changed" => "The configured Git remote changed after preflight. Check the checkout's fetch/push mapping before retrying.",
                "lock" => "The Git metadata lock could not be acquired. Let other Git work finish before retrying; no lock was removed.",
                _ => reason
            };
        }
        throw new RunSetupException($"Could not set up the isolated worktree at {stage} (exit {result.ExitCode}). {reason} " +
            "No Copilot task was launched. Existing work is preserved. If the run directory was created, its private prepare.stderr contains the original command error; review/redact it before sharing.");
    }

    async Task<int> WaitForExitAsync(Entry e, CopilotProcessResult followed, CancellationToken token)
    {
        if (followed.ExitCode != 0)
            Update(e, s => s with { Error = $"Live output disconnected ({(followed.ExitCode == -1 ? "transport failure" : $"exit {followed.ExitCode}")}); still monitoring the owned task. " +
                "It has not been cancelled. Inspect its supervised log for output." });
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var result = await InvokeRun("status", e.Environment!, StatusScript,
                [e.Environment!.Bgtask, e.TaskName], token: token).ConfigureAwait(false);
            if (store is not null)
            {
                var task = ReadOwnedTask(e, result);
                if (task.Status == "exited" && task.ExitCode is { } code)
                {
                    var ownership = await VerifyRunAsync(e, token).ConfigureAwait(false);
                    if (ownership[0] != "OWNED" || ownership[1] != "FREE")
                        throw new RunSetupException("The recorded supervisor exited but owned workspace/process-group stop could not be confirmed. " +
                            "Work and its reservation are retained; inspect its execution lock before retrying.");
                    return code;
                }
                if (task.Status != "running")
                    throw new RunSetupException("The owned task's terminal state could not be confirmed. Work and its reservation are retained; check its supervised status.");
            }
            else
            {
                RequireSuccess(result, "Could not read the owned managed task status. Its actual exit is unconfirmed.");
                using var json = JsonDocument.Parse(result.StandardOutput);
                if (json.RootElement.GetProperty("status").GetProperty("state").GetString() != "running")
                    return ReadExitCode(result);
            }
            await Task.Delay(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
        }
    }

    async Task<CopilotProcessResult> FollowAsync(Entry e, CancellationToken token)
    {
        try
        {
            return await InvokeRun("follow", e.Environment!, FollowScript, [e.Environment!.Bgtask, e.TaskName],
                stdout: text => Append(e, text, false), stderr: text => Append(e, text, true), token: token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or Win32Exception)
        {
            token.ThrowIfCancellationRequested();
            return new(-1, "", "");
        }
    }

    static void RequireSuccess(CopilotProcessResult result, string message)
    {
        if (result.ExitCode != 0) throw new RunSetupException(message);
    }

    static string[] ProtocolFields(string output)
    {
        const string marker = "ADOPRVIEW1\0";
        var start = output.IndexOf(marker, StringComparison.Ordinal);
        return start < 0 ? [] : output[(start + marker.Length)..].TrimEnd('\0').Split('\0');
    }

    internal static EnvironmentInfo ParseEnvironment(string output, CopilotRunRequest request)
    {
        var f = ProtocolFields(output);
        if (f.Length < 9 || f.Take(7).Any(string.IsNullOrWhiteSpace))
            throw new RunSetupException("WSL preflight returned invalid environment data.");
        var hasRegistry = f.Length >= 13 && f[^4] == "ADOPRVIEW_TASK_REGISTRY" && f[^1] == "END_TASK_REGISTRY";
        var xdgConfigHome = hasRegistry ? f[^3] : null;
        var bgtaskStateDirectory = hasRegistry ? f[^2] : null;
        if (hasRegistry && (!xdgConfigHome!.StartsWith('/') ||
            bgtaskStateDirectory!.Length != 0 && !bgtaskStateDirectory.StartsWith('/')))
            throw new RunSetupException("WSL preflight returned invalid task registry data. No task was launched.");
        var fetchMatched = false;
        for (var i = 9; i + 3 < (hasRegistry ? f.Length - 4 : f.Length); i += 4)
        {
            if (!RemoteMatches(f[i + 1], request.Organization, request.Project, request.Repository)) continue;
            fetchMatched = true;
            // Only push-authorized runs depend on where pushes go; every effective push URL must be this repository.
            if (request.PushToSource && (!Regex.IsMatch(f[i + 3], @"\A[0-9a-f]{64}\z") ||
                !f[i + 2].Split('\n').All(u => RemoteMatches(u, request.Organization, request.Project, request.Repository))))
                continue;
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(f[i + 1]))).ToLowerInvariant();
            return new(f[0], f[3], f[4], f[5], f[6], f[7], f[i], hash, f[2], f[8], f[i + 3], xdgConfigHome, bgtaskStateDirectory);
        }
        throw new RunSetupException(fetchMatched
            ? "This run is authorized to publish, but no Git remote in the configured WSL checkout has a fetch URL and every effective push URL (including pushurl and pushInsteadOf rewrites) matching this PR's exact organization, project and repository. Nothing was pushed, Git configuration was not changed, and no worktree or Copilot task was created."
            : "The configured WSL checkout has no Git remote matching this PR's exact organization, project and repository. No worktree or Copilot task was created.");
    }

    internal static bool RemoteMatches(string remote, string org, string project, string repo)
    {
        string[] parts;
        if (remote.StartsWith("git@ssh.dev.azure.com:", StringComparison.OrdinalIgnoreCase))
        {
            parts = remote["git@ssh.dev.azure.com:".Length..].Split('/');
            return parts.Length == 4 && parts[0] == "v3" && Equal(parts[1], org) && Equal(parts[2], project) && EqualRepo(parts[3], repo);
        }
        if (!Uri.TryCreate(remote, UriKind.Absolute, out var uri) || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            return false;
        parts = uri.AbsolutePath.Trim('/').Split('/');
        if (uri.Scheme == "ssh" && uri.Host.Equals("ssh.dev.azure.com", StringComparison.OrdinalIgnoreCase))
            return parts.Length == 4 && parts[0] == "v3" && Equal(parts[1], org) && Equal(parts[2], project) && EqualRepo(parts[3], repo);
        if (uri.Scheme != "https" || !uri.IsDefaultPort) return false;
        if (uri.Host.Equals("dev.azure.com", StringComparison.OrdinalIgnoreCase))
            return parts.Length == 4 && Equal(parts[0], org) && Equal(parts[1], project) && parts[2] == "_git" && EqualRepo(parts[3], repo);
        if (uri.Host.Equals(org + ".visualstudio.com", StringComparison.OrdinalIgnoreCase))
        {
            if (parts.Length == 4 && parts[0].Equals("DefaultCollection", StringComparison.OrdinalIgnoreCase)) parts = parts[1..];
            return parts.Length == 3 && Equal(parts[0], project) && parts[1] == "_git" && EqualRepo(parts[2], repo);
        }
        return false;
        static bool Equal(string encoded, string expected) =>
            Uri.UnescapeDataString(encoded).Equals(expected, StringComparison.OrdinalIgnoreCase);
        static bool EqualRepo(string encoded, string expected) => Equal(encoded, expected);
    }

    static void CheckCli(string help)
    {
        var required = new[] { "--no-ask-user", "--stream", "--no-color", "--deny-tool", "--yolo", "--session-id", "--resume" };
        var missing = required.Where(option =>
            !Regex.IsMatch(help, @"(?<![\w-])" + Regex.Escape(option) + @"(?![\w-])", RegexOptions.CultureInvariant)).ToArray();
        if (missing.Length != 0)
            throw new RunSetupException("The installed WSL Copilot CLI does not advertise required headless inline-run options: " +
                string.Join(", ", missing) + ". Check 'copilot --help' in the configured WSL distribution and update that CLI if needed.");
    }

    static int ReadExitCode(CopilotProcessResult result)
    {
        RequireSuccess(result, "Could not read the owned managed task status.");
        try
        {
            using var json = JsonDocument.Parse(result.StandardOutput);
            var status = json.RootElement.GetProperty("status");
            if (status.GetProperty("state").GetString() == "exited")
                return status.GetProperty("exited").GetProperty("code").GetInt32();
        }
        catch (JsonException) { }
        catch (KeyNotFoundException) { }
        throw new RunSetupException("The managed task did not report a real exit code; no completion is claimed.");
    }

    void Update(Entry e, Func<CopilotRunState, CopilotRunState> update)
    {
        lock (e.PersistenceGate)
        {
            CopilotRunState next;
            SavedRun saved;
            lock (gate) { next = update(e.State) with { Revision = e.State.Revision + 1 }; saved = Save(e, next); }
            if (store is not null && e.DriverLease is not null) store.Write(saved);
            lock (gate)
            {
                e.State = next with { Output = e.State.Output, OutputOffset = e.State.OutputOffset };
                e.Dirty = true;
            }
        }
    }

    void Append(Entry e, string text, bool stderr, bool history = false, CancellationToken token = default)
    {
        lock (e.OutputGate)
        {
            if (e.Detaching || token.IsCancellationRequested || !history && e.Cancellation.IsCancellationRequested) return;
            var clean = (stderr ? e.StderrFilter : e.StdoutFilter).Filter(text);
            if (clean.Length == 0) return;
            e.Output.Append(clean);
            e.OutputOffset += clean.Length;
            e.OutputDirty = true;
        }
    }

    static void CaptureOutput(Entry e)
    {
        lock (e.OutputGate)
        {
            if (!e.OutputDirty) return;
            var output = e.Output.ToString();
            if (e.Output.Truncated)
            {
                const string prefix = "[Earlier output truncated]\n";
                var start = prefix.Length;
                if (char.IsLowSurrogate(output[start])) start++;
                output = prefix + output[start..];
            }
            e.State = e.State with { Output = output, OutputOffset = e.OutputOffset };
            e.OutputDirty = false;
            e.Dirty = true;
        }
    }

    void FlushNotifications()
    {
        lock (notificationGate)
        {
            CopilotRunState[] changed;
            lock (gate)
            {
                foreach (var e in runs.Values) CaptureOutput(e);
                changed = runs.Values.Where(e => e.Dirty).Select(e => { e.Dirty = false; return e.State; }).ToArray();
            }
            foreach (var state in changed)
                if (Changed is { } handlers)
                    foreach (Action<CopilotRunState> handler in handlers.GetInvocationList())
                        try { handler(state); } catch { /* A UI subscriber cannot orphan an owned task. */ }
        }
    }

    sealed class Entry(CopilotRunState state)
    {
        public CopilotRunState State = state;
        public readonly CancellationTokenSource Cancellation = new();
        public readonly CancellationTokenSource DetachCancellation = new();
        public readonly TerminalFilter StdoutFilter = new(), StderrFilter = new();
        public readonly object OutputGate = new(), PersistenceGate = new();
        public readonly OutputTail Output = new(state.Output);
        public long OutputOffset = state.OutputOffset;
        public bool OutputDirty;
        public Task Completion = Task.CompletedTask;
        public Task<CopilotRunState?>? StopWork;
        public string TaskName => "ado-prview-" + State.RunId;
        public string? RunDirectory;
        public EnvironmentInfo? Environment;
        public NativeFixSupervisor.Specification? Native;
        public bool TaskConfirmedStopped, UncertainStop, Dirty = true;
        public bool Detaching, LaunchIntent;
        public bool HistoryReplayStarted, HistoryReplayCompleted;
        public string OwnershipToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        public FileStream? DriverLease;
        public string? TaskIdentity;
        public readonly TaskCompletionSource Reconciled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal sealed record EnvironmentInfo(string Distribution, string Root, string CommonDirectory, string Copilot,
        string Bgtask, string Help, string Remote, string RemoteHash, string Home, string CopilotHome, string? PushHash = null,
        string? XdgConfigHome = null, string? BgtaskStateDirectory = null);
    sealed class RunSetupException(string message) : Exception(message);

    internal sealed class OutputTail
    {
        char[] buffer = [];
        int start, count;
        public bool Truncated { get; private set; }
        public OutputTail(string initial) => Append(initial);
        public void Append(string text)
        {
            if (text.Length == 0) return;
            Truncated |= text.Length > MaxOutputCharacters - count;
            var required = Math.Min(MaxOutputCharacters, count + Math.Min(text.Length, MaxOutputCharacters));
            if (required > buffer.Length)
            {
                var next = new char[Math.Min(MaxOutputCharacters, Math.Max(required, Math.Max(256, buffer.Length * 2)))];
                var retained = Math.Min(count, buffer.Length - start);
                buffer.AsSpan(start, retained).CopyTo(next);
                buffer.AsSpan(0, count - retained).CopyTo(next.AsSpan(retained));
                buffer = next;
                start = 0;
            }
            if (text.Length >= buffer.Length)
            {
                text.AsSpan(text.Length - buffer.Length).CopyTo(buffer);
                start = 0; count = buffer.Length;
                return;
            }
            var end = (start + count) % buffer.Length;
            var first = Math.Min(text.Length, buffer.Length - end);
            text.AsSpan(0, first).CopyTo(buffer.AsSpan(end));
            text.AsSpan(first).CopyTo(buffer);
            var overflow = Math.Max(0, count + text.Length - buffer.Length);
            start = (start + overflow) % buffer.Length;
            count = Math.Min(buffer.Length, count + text.Length);
        }
        public override string ToString() => string.Create(count, this, (span, tail) =>
        {
            var first = Math.Min(tail.count, tail.buffer.Length - tail.start);
            tail.buffer.AsSpan(tail.start, first).CopyTo(span);
            tail.buffer.AsSpan(0, tail.count - first).CopyTo(span[first..]);
        });
    }

    sealed class TerminalFilter
    {
        int state;
        public string Filter(string value)
        {
            var b = new StringBuilder(value.Length);
            foreach (var c in value)
            {
                switch (state)
                {
                    case 1: state = c == '[' ? 2 : c is ']' or 'P' or '^' or '_' ? 3 : 0; break;
                    case 2: if (c is >= '@' and <= '~') state = 0; break;
                    case 3: if (c is '\a' or '\u009c') state = 0; else if (c == '\u001b') state = 4; break;
                    case 4: state = c == '\\' ? 0 : 3; break;
                    default:
                        if (c == '\u001b') state = 1;
                        else if (c == '\u009b') state = 2;
                        else if (c is '\u009d' or '\u0090') state = 3;
                        else if (c == '\r') b.Append('\n');
                        else if (c is '\n' or '\t' || !char.IsControl(c)) b.Append(c);
                        break;
                }
            }
            return b.ToString();
        }
    }

    internal const string SourceEnvironmentScript = """
        set -euo pipefail
        # Source only the current Linux user's regular environment files; never print their values.
        inherited_env="${ADO_PRVIEW_BASH_ENV-}"
        envfile="$HOME/.config/bash/environment"
        if [[ -f "$envfile" && -O "$envfile" && ! -L "$envfile" ]]; then source "$envfile" >/dev/null; fi
        requested_env="${inherited_env:-${BASH_ENV-}}"
        if [[ -n "$requested_env" && "$requested_env" != "$envfile" ]]; then
          [[ -f "$requested_env" && -O "$requested_env" && ! -L "$requested_env" ]] || exit 71
          source "$requested_env" >/dev/null
        fi
        if [[ -n "$requested_env" ]]; then
          [[ -f "$requested_env" && -O "$requested_env" && ! -L "$requested_env" ]] || exit 71
          export BASH_ENV="$requested_env"
        fi
        export NO_COLOR=1 TERM=dumb GIT_TERMINAL_PROMPT=0 GCM_INTERACTIVE=never
        """;

    internal const string EnvironmentScript = SourceEnvironmentScript + "\n" + """
        if ! command -v copilot >/dev/null 2>&1 && [[ -f "$HOME/.nvm/nvm.sh" && -O "$HOME/.nvm/nvm.sh" && ! -L "$HOME/.nvm/nvm.sh" ]]; then
          source "$HOME/.nvm/nvm.sh" >/dev/null
          nvm use default --silent >/dev/null
        fi
        if ! command -v copilot >/dev/null 2>&1 && [[ -x "$HOME/.local/bin/copilot" ]]; then
          export PATH="$PATH:$HOME/.local/bin"
        fi
        export NO_COLOR=1 TERM=dumb GIT_TERMINAL_PROMPT=0 GCM_INTERACTIVE=never
        """;

    internal const string PreflightDiagnosticsScript = """
        set -Eeuo pipefail
        preflight_stage=environment
        preflight_fail() {
          printf 'ADOPRVIEW_PREFLIGHT:%s:%s\n' "$preflight_stage" "$1" >&2
          exit "$1"
        }
        trap 'preflight_fail "$?"' ERR
        """;

    internal const string PreflightScript = """
        preflight_stage=checkout
        cwd="$1"; repo="$2"
        if [[ -z "$cwd" ]]; then cwd="$HOME/clones/$repo"; fi
        if [[ "$cwd" == "~" ]]; then cwd="$HOME"; elif [[ "$cwd" == "~/"* ]]; then cwd="$HOME/${cwd:2}"; fi
        [[ "$cwd" == /* && -d "$cwd" ]] || preflight_fail 72
        cd -- "$cwd"
        preflight_stage=git
        root="$(git rev-parse --show-toplevel 2>/dev/null)"
        cd -- "$root"; root="$(pwd -P)"
        common="$(git rev-parse --git-common-dir)"
        common="$(cd -- "$common" && pwd -P)"
        preflight_stage=copilot
        cli="$(command -v copilot || true)"
        [[ "$cli" == /* && -x "$cli" ]] || preflight_fail 73
        preflight_stage=bgtask
        bg="$(command -v bgtask || true)"
        if [[ -z "$bg" && -x "$HOME/go/bin/bgtask" ]]; then bg="$HOME/go/bin/bgtask"; fi
        [[ "$bg" == /* && -x "$bg" ]] || preflight_fail 73
        for dependency in flock setsid python3; do
          preflight_stage="$dependency"
          command -v "$dependency" >/dev/null
        done
        preflight_stage=copilot-help
        help="$("$cli" --help)"
        preflight_stage=bgtask-help
        "$bg" --help >/dev/null
        preflight_stage=copilot-home
        copilot_home="${COPILOT_HOME:-$HOME/.copilot}"
        [[ "$copilot_home" == /* ]] || preflight_fail 73
        preflight_stage=distribution
        [[ -n "${WSL_DISTRO_NAME-}" ]] || preflight_fail 73
        printf 'ADOPRVIEW1\0%s\0%s\0%s\0%s\0%s\0%s\0%s\0%s\0%s\0' "${WSL_DISTRO_NAME:?}" "$(id -un)" "$HOME" "$root" "$common" "$cli" "$bg" "$help" "$copilot_home"
        preflight_stage=remotes
        remotes="$(git remote)"
        while IFS= read -r remote; do
          [[ -n "$remote" ]] || continue
          url="$(git remote get-url "$remote")"
          push="$(git remote get-url --push --all "$remote")"
          pushhash="$(git remote get-url --push --all "$remote" | sha256sum)"
          printf '%s\0%s\0%s\0%s\0' "$remote" "$url" "$push" "${pushhash%% *}"
        done <<< "$remotes"
        xdg_config="${XDG_CONFIG_HOME:-$HOME/.config}"
        [[ "$xdg_config" == /* ]] || xdg_config="$root/$xdg_config"
        bg_state="${BGTASK_STATE_DIR-}"
        if [[ -n "$bg_state" && "$bg_state" != /* ]]; then bg_state="$root/$bg_state"; fi
        printf 'ADOPRVIEW_TASK_REGISTRY\0%s\0%s\0END_TASK_REGISTRY\0' "$xdg_config" "$bg_state"
        trap - ERR
        """;

    internal const string PrepareScript = """
        prepare_stage=checkout; prepare_reason=command; prepare_error=""
        exec 6>&2
        prepare_fail() {
          code="$1"
          trap - ERR
          if [[ -n "$prepare_error" && -f "$prepare_error" ]]; then
            detail="$(tail -c 8192 -- "$prepare_error")"; detail="${detail,,}"
            case "$detail" in
              *"authentication failed"*|*"permission denied (publickey)"*|*"could not read username"*|*"could not read password"*|*"access denied"*|*"repository not found"*|*"tf401019"*|*"returned error: 401"*|*"returned error: 403"*) prepare_reason=authentication ;;
              *"could not resolve"*|*"unable to access"*|*"connection refused"*|*"connection timed out"*|*"host key verification failed"*) prepare_reason=network ;;
              *"already exists"*|*"already locked"*|*"is already checked out"*|*"could not lock"*) prepare_reason=conflict ;;
              *"unknown option"*|*"not a git repository"*|*"not a git command"*|*"invalid gitfile"*|*"not supported"*) prepare_reason=unsupported ;;
              *"git-lfs"*|*"filter-process"*|*"smudge filter"*|*"external filter"*|*"not found"*|*"cannot run"*) prepare_reason=dependency ;;
              *"permission denied"*|*"no space left"*|*"file name too long"*|*"read-only file system"*|*"cannot create"*|*"no such file or directory"*) prepare_reason=path ;;
            esac
          fi
          printf 'ADOPRVIEW_PREPARE:%s:%s:%s\n' "$prepare_stage" "$prepare_reason" "$code" >&6
          exit "$code"
        }
        set -E
        trap 'prepare_fail "$?"' ERR
        root="$1"; common="$2"; remote="$3"; remotehash="$4"; sourceref="$5"; commit="$6"; id="$7"; prid="$8"; nonce="$9"; session="${10}"; pushhash="${11-}"
        [[ "$id" =~ ^[0-9a-f]{32}$ && "$commit" =~ ^([0-9a-f]{40}|[0-9a-f]{64})$ ]] || prepare_fail 74
        cd -- "$root"
        [[ "$(cd -- "$(git rev-parse --git-common-dir)" && pwd -P)" == "$common" ]] || prepare_fail 74
        prepare_stage=source-ref
        git check-ref-format "$sourceref" >/dev/null
        [[ "$sourceref" == refs/heads/* ]] || prepare_fail 74
        prepare_stage=remote; prepare_reason=remote-changed
        actual="$(git remote get-url "$remote")"; actual="$(printf %s "$actual" | sha256sum)"; actual="${actual%% *}"
        [[ "$actual" == "$remotehash" ]] || prepare_fail 74
        if [[ -n "$pushhash" ]]; then
          actual="$(git remote get-url --push --all "$remote" | sha256sum)"
          [[ "${actual%% *}" == "$pushhash" ]] || prepare_fail 74
        fi
        prepare_stage=run-directory; prepare_reason=path
        base="$HOME/.local/state/ado-prview/runs"
        mkdir -p -- "$base"
        [[ -O "$base" && ! -L "$base" ]] || prepare_fail 74
        run="$base/$id"; mkdir -m 700 -- "$run"
        worktree="$run/worktree"; branch="ado-prview/pr-$prid-$id"; ref="refs/ado-prview/$id/source"
        prepare_error="$run/prepare.stderr"
        umask 077
        exec 2>"$prepare_error"
        prepare_stage=metadata-lock; prepare_reason=lock
        exec 9>"$common/ado-prview.metadata.lock"
        flock -w 60 9
        prepare_stage=fetch; prepare_reason=command
        git -c core.hooksPath=/dev/null fetch --quiet --no-tags --no-recurse-submodules --no-write-fetch-head -- "$remote" "$sourceref:$ref"
        prepare_stage=source-commit; prepare_reason=source-moved
        [[ "$(git rev-parse "$ref^{commit}")" == "$commit" ]] || prepare_fail 75
        prepare_stage=worktree; prepare_reason=command
        git -c core.hooksPath=/dev/null worktree add --quiet --no-track -b "$branch" -- "$worktree" "$commit"
        printf 'ADOPRVIEW1\0WORKTREE\0%s\0%s\0' "$run" "$worktree"
        prepare_stage=ownership; prepare_reason=path
        printf '%s\n%s\n%s\n%s\n%s\n' "$root" "$branch" "$commit" "$nonce" "$session" > "$run/ownership"
        chmod 600 "$run/ownership"
        trap - ERR
        """;

    internal const string StagePromptScript = """
        run="$1"
        [[ -d "$run" && -O "$run" && ! -L "$run" && -f "$run/ownership" ]] || exit 76
        umask 077
        set -o noclobber
        cat > "$run/prompt"
        """;

    internal const string RunnerScript = """
        set -euo pipefail
        cli="$1"; run="$2"; session="$3"; nonce="$4"; mode="$5"
        # Only *-push modes (new deliberate push-authorized launches) omit the git push deny.
        denies=(--deny-tool 'shell(git push)' --deny-tool 'shell(gh pr merge)' --deny-tool 'shell(az repos pr update)')
        if [[ "$mode" == *-push ]]; then denies=(--deny-tool 'shell(gh pr merge)' --deny-tool 'shell(az repos pr update)'); fi
        [[ -f "$run/ownership" && -O "$run/ownership" && ! -L "$run/ownership" ]] || exit 76
        mapfile -t receipt < "$run/ownership"
        [[ "${receipt[3]-}" == "$nonce" && "${receipt[4]-}" == "$session" ]] || exit 76
        exec 8>"$run/task.lock"; flock -n 8 || exit 78
        if [[ "$mode" == start || "$mode" == start-push ]]; then
          [[ -f "$run/prompt" && -O "$run/prompt" && ! -L "$run/prompt" ]] || exit 76
          exec 3< "$run/prompt"; rm -- "$run/prompt"
          sessionargs=(--session-id "$session")
        elif [[ "$mode" == resume || "$mode" == resume-push ]]; then
          exec 3</dev/null
          sessionargs=(--resume "$session" --prompt "Continue the interrupted task in this saved session from where it stopped; preserve its original instructions and scope. Do not start a new task.")
        else exit 76; fi
        unset COPILOT_ALLOW_ALL
        export COPILOT_ASSISTED_APPROVAL=false NO_COLOR=1 TERM=dumb
        set +e
        child=""; child_identity=""; interrupted=0
        read_cli_identity() {
          local stat fields
          [[ -n "$child" && -r "/proc/$child/stat" ]] || return 1
          IFS= read -r stat < "/proc/$child/stat" || return 1
          read -ra fields <<< "${stat##*) }"
          [[ "${fields[1]-}" == "$$" && "${fields[2]-}" == "$child" && "${fields[3]-}" == "$child" && -n "${fields[19]-}" ]] || return 1
          printf '%s:%s:%s:%s' "${fields[1]}" "${fields[2]}" "${fields[3]}" "${fields[19]}"
        }
        owns_cli_group() {
          [[ -n "$child_identity" && "$(read_cli_identity)" == "$child_identity" ]]
        }
        stop_cli() {
          interrupted=143
          trap '' TERM INT
          # Refuse PID reuse or a missing leader; the execution lock must still prove every descendant stopped.
          if owns_cli_group; then
            kill -TERM -- "-$child" 2>/dev/null || true
            for attempt in {1..10}; do
              if ! owns_cli_group; then break; fi
              sleep 0.1
            done
            if owns_cli_group; then kill -KILL -- "-$child" 2>/dev/null || true; fi
          fi
        }
        trap stop_cli TERM INT
        setsid "$cli" --stream on --no-color --no-ask-user --yolo "${sessionargs[@]}" "${denies[@]}" <&3 &
        child=$!
        for attempt in {1..10}; do
          child_identity="$(read_cli_identity)" && break
          sleep 0.01
        done
        if [[ "$interrupted" != 0 ]]; then stop_cli; fi
        wait "$child"; code=$?
        if [[ "$interrupted" != 0 ]]; then wait "$child"; code="$interrupted"; fi
        trap - TERM INT
        umask 077
        printf '%s\n%s\n%s\n' "$nonce" "$session" "$code" > "$run/outcome.tmp"
        mv -- "$run/outcome.tmp" "$run/outcome"
        exit "$code"
        """;

    internal const string LaunchScript = """
        bg="$1"; name="$2"; worktree="$3"; cli="$4"; run="$5"; runner="$6"; session="$7"; nonce="$8"; mode="$9"
        [[ -d "$worktree" && -f "$run/ownership" ]] || exit 76
        [[ ! -L "$run/launch.lock" && ! -L "$run/task.lock" ]] || exit 76
        exec 7>"$run/launch.lock"; flock -n 7 || exit 78
        exec 8>"$run/task.lock"; flock -n 8 || exit 78
        flock -u 8
        "$bg" run --name "$name" --dir "$worktree" -- bash --noprofile --norc -c "$runner" ado-prview-runner "$cli" "$run" "$session" "$nonce" "$mode" 7>&- 8>&-
        """;
    internal const string FollowScript = "\"$1\" logs \"$2\" --follow";
    internal const string StatusScript = "\"$1\" status \"$2\" --json";
    internal const string StopScript = "\"$1\" stop \"$2\" --timeout 3s";
    internal const string DiscardPromptScript = """
        run="$1"
        if [[ -d "$run" && -O "$run" && ! -L "$run" && -f "$run/prompt" && ! -L "$run/prompt" ]]; then rm -- "$run/prompt"; fi
        """;
    internal const string CleanupScript = """
        root="$1"; common="$2"; run="$3"; id="$4"; commit="$5"; nonce="$6"; session="$7"; bg="$8"; name="$9"; remote="${10}"; remotehash="${11}"; sourceref="${12}"
        [[ "$run" == "$HOME/.local/state/ado-prview/runs/$id" && "$id" =~ ^[0-9a-f]{32}$ &&
           -f "$run/ownership" && -O "$run/ownership" && ! -L "$run/ownership" && ! -L "$run" ]] || exit 77
        mapfile -t receipt < "$run/ownership"
        [[ "${receipt[0]}" == "$root" && "${receipt[2]}" == "$commit" && "${receipt[1]}" == ado-prview/pr-*-"$id" &&
           "${receipt[3]-}" == "$nonce" && "${receipt[4]-}" == "$session" ]] || exit 77
        branch="${receipt[1]}"; worktree="$run/worktree"; ref="refs/ado-prview/$id/source"
        [[ -d "$worktree" && ! -L "$worktree" ]] || exit 77
        cd -- "$root"
        [[ "$(cd -- "$(git rev-parse --git-common-dir)" && pwd -P)" == "$common" ]] || exit 77
        exec 9>"$common/ado-prview.metadata.lock"; flock -w 60 9
        [[ ! -L "$run/task.lock" ]] || exit 77
        exec 8>"$run/task.lock"; flock -n 8 || { printf 'ADOPRVIEW1\0RETAINED\0execution lock is held\0'; exit 0; }
        task="$("$bg" status "$name" --json)" || exit 77
        printf '%s' "$task" | python3 -c 'import json,sys; t=json.load(sys.stdin); a=t["command"]; s=t["status"]; assert t["cwd"]==sys.argv[1] and t["name"]==sys.argv[2] and a[-3]==sys.argv[3] and a[-2]==sys.argv[4] and s["state"]=="exited" and s["exited"]["code"]==0' "$worktree" "$name" "$session" "$nonce" || exit 77
        [[ "$(git -C "$worktree" rev-parse --show-toplevel)" == "$worktree" ]] || exit 77
        [[ "$(git -C "$worktree" rev-parse --path-format=absolute --git-common-dir)" == "$common" ]] || exit 77
        [[ "$(git -C "$worktree" symbolic-ref HEAD)" == "refs/heads/$branch" ]] || exit 77
        [[ -z "$(git -C "$worktree" status --porcelain --untracked-files=all --ignored=matching)" ]] || { printf 'ADOPRVIEW1\0RETAINED\0uncommitted, untracked or ignored files remain\0'; exit 0; }
        head="$(git -C "$worktree" rev-parse HEAD)"
        publishedref="refs/ado-prview/$id/published"
        if [[ "$head" != "$commit" ]]; then
          actual="$(git remote get-url "$remote")"; actual="$(printf %s "$actual" | sha256sum)"; actual="${actual%% *}"
          [[ "$actual" == "$remotehash" && "$sourceref" == refs/heads/* ]] || exit 77
          git -c core.hooksPath=/dev/null fetch --quiet --no-tags --no-recurse-submodules --no-write-fetch-head -- "$remote" "$sourceref:$publishedref" 2>/dev/null ||
            { printf 'ADOPRVIEW1\0RETAINED\0publication could not be verified\0'; exit 0; }
          git merge-base --is-ancestor "$head" "$publishedref" ||
            { printf 'ADOPRVIEW1\0RETAINED\0commits are not published in the intended PR source\0'; exit 0; }
        fi
        # Delete the owned branch and refs only after Git really removed the worktree (it refuses, e.g., with initialized submodules).
        git -c core.hooksPath=/dev/null worktree remove -- "$worktree" ||
          { printf 'ADOPRVIEW1\0RETAINED\0git refused to remove the worktree (for example it has initialized submodules); it remains registered at %s\0' "$worktree"; exit 0; }
        git update-ref -d "refs/heads/$branch" "$head"
        git update-ref -d "$ref" "$commit"
        git update-ref -d "$publishedref"
        printf 'ADOPRVIEW1\0REMOVED\0'
        """;
}

public sealed class WslCopilotRunTransport : ICopilotRunTransport
{
    internal static string WslExecutable => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "wsl.exe");

    internal static async Task<string[]> ListDistributionsAsync()
    {
        var info = new ProcessStartInfo(WslExecutable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.Unicode, StandardErrorEncoding = Encoding.Unicode
        };
        info.ArgumentList.Add("--list");
        info.ArgumentList.Add("--quiet");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        CopilotProcessResult result;
        try { result = await ExecuteProcessAsync(info, null, null, null, deadline.Token).ConfigureAwait(false); }
        catch (Win32Exception ex)
        { throw new InvalidOperationException($"WSL distro discovery could not start (Windows error {ex.NativeErrorCode}). Install/enable WSL and a distro, or choose Windows Fix."); }
        catch (OperationCanceledException)
        { throw new InvalidOperationException("WSL distro discovery timed out. Check 'wsl --list --quiet' outside the app, or choose Windows Fix."); }
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"WSL distro discovery failed (exit {result.ExitCode}). Check 'wsl --list --quiet' outside the app, or choose Windows Fix.");
        return result.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim()).Where(s => s.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
    }

    public async Task<CopilotProcessResult> ExecuteAsync(CopilotProcessRequest request, Action<string>? stdout,
        Action<string>? stderr, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo("wsl.exe")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        if (request.Distribution is not null) { info.ArgumentList.Add("--distribution"); info.ArgumentList.Add(request.Distribution); }
        // POSIX sh does not auto-source BASH_ENV. Preserve its path for explicit ownership checks in bash.
        foreach (var arg in new[] { "--exec", "/bin/sh", "-c",
            "export ADO_PRVIEW_BASH_ENV=\"${BASH_ENV-}\"; unset BASH_ENV; exec \"$@\"", "ado-prview-env" })
            info.ArgumentList.Add(arg);
        if (request.Operation != "follow")
            foreach (var arg in new[] { "timeout", "--signal=TERM", "--kill-after=5s",
                request.Operation is "stop" or "status" or "verify-run" ? "10s" : "120s" }) info.ArgumentList.Add(arg);
        // Raw string literals inherit the Windows source file's line endings, unlike prompt stdin.
        foreach (var arg in new[] { "bash", "--noprofile", "--norc", "-c", request.Script.Replace("\r\n", "\n"), "ado-prview" })
            info.ArgumentList.Add(arg);
        foreach (var arg in request.Arguments) info.ArgumentList.Add(arg);
        return await ExecuteProcessAsync(info, request.StandardInput, stdout, stderr, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<CopilotProcessResult> ExecuteProcessAsync(ProcessStartInfo info, string? input,
        Action<string>? stdout, Action<string>? stderr, CancellationToken cancellationToken)
    {
        using var process = new Process { StartInfo = info };
        cancellationToken.ThrowIfCancellationRequested();
        process.Start();
        // Kill only this invocation's Windows process tree. Managed Linux tasks are stopped separately by exact unique name.
        using var registration = cancellationToken.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        });
        var output = new StringBuilder();
        var errors = new StringBuilder();
        async Task Drain(StreamReader reader, StringBuilder capture, Action<string>? emit)
        {
            var buffer = new char[4096];
            int count;
            try
            {
                while ((count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) != 0)
                {
                    var text = new string(buffer, 0, count);
                    emit?.Invoke(text);
                    if (capture.Length < CopilotRunService.MaxOutputCharacters)
                        capture.Append(text.AsSpan(0, Math.Min(text.Length, CopilotRunService.MaxOutputCharacters - capture.Length)));
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        }
        var outTask = Drain(process.StandardOutput, output, stdout);
        var errTask = Drain(process.StandardError, errors, stderr);
        try
        {
            if (input is not null)
                await process.StandardInput.WriteAsync(input.AsMemory(), cancellationToken).ConfigureAwait(false);
            process.StandardInput.Close();
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            await Task.WhenAll(outTask, errTask).WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            return new(process.ExitCode, output.ToString(), errors.ToString());
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            try
            {
                await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                await Task.WhenAll(outTask, errTask).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                process.StandardOutput.Dispose();
                process.StandardError.Dispose();
                _ = Task.WhenAll(outTask, errTask).ContinueWith(t => _ = t.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                throw new IOException("The owned WSL transport did not close within its cleanup limit. The supervised task stop remains unconfirmed.");
            }
            throw;
        }
    }
}
