using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AdoPrView;

internal sealed record MergeOrderCheck(string Status, string Detail);

internal interface IMergeOrderValidator
{
    Task<MergeOrderCheck> CheckAsync(string commit, CancellationToken ct);
}

internal sealed class MergeOrderCleanupException(string path, Exception? inner = null) : InvalidOperationException(
    $"Could not confirm merge-order validator cleanup. No ranks were assigned; temporary files were retained at {path}.", inner);

internal sealed class MergeOrderLocal(MergeOrderGit git, string work, (string Backend, string? Distro) host,
    string? nativeSearchPath = null) : IMergeOrderValidator
{
    readonly MergeOrderGo _go = new(host, nativeSearchPath);
    internal bool CleanupUnconfirmed { get; private set; }

    static readonly Regex PrerequisiteFailure = new(
        @"module lookup disabled|GOPROXY=off|reading file:|requires go >=|requires go[0-9]|go: download go|go.sum entry|no such tool|executable file not found|no space left on device|signal: killed|resource temporarily unavailable|failed to create new OS thread|permission denied",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex GoVersion = new(@"^go version go(\d+\.\d+)", RegexOptions.CultureInvariant);

    internal async Task<MergeOrderCheck> PrepareAsync(CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            InitScratch(work);
            var version = await _go.RunAsync(work, ["version"], limit.Token);
            if (version.ExitCode == 125 && host.Backend == "wsl")
                return Unavailable($"Could not start the validator in {_go.Label}. Check the distro, /usr/bin/python3, and access to the temporary Windows directory.");
            var match = GoVersion.Match(version.Text);
            if (version.ExitCode != 0 || version.Overflow || !match.Success)
                return Unavailable($"Could not run installed Go on {_go.Label}. Check that Go is on that host's PATH.");
            return Version.TryParse(match.Groups[1].Value, out var installed) && installed >= new Version(1, 20)
                ? new("passed", "") : Unavailable($"Install Go 1.20 or later on {_go.Label} for merge-order validation.");
        }
        catch (MergeOrderCleanupException) { CleanupUnconfirmed = true; throw; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { return Unavailable($"Timed out checking for Go on {_go.Label}."); }
        catch (Win32Exception)
        { return Unavailable($"Could not start the Go validator on {_go.Label}. Check the selected Copilot Fix host and installed tools."); }
    }

    public async Task<MergeOrderCheck> CheckAsync(string commit, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(75));
        var token = limit.Token;
        var trial = Path.Combine(work, Guid.NewGuid().ToString("N"));
        var source = Path.Combine(trial, "src");
        try
        {
            InitScratch(trial);
            var modules = await git.ExportTreeAsync(commit, source, token);
            if (modules.Length == 0) return Unavailable("No tracked Go modules outside vendor or testdata.");
            if (modules.Length > 64 || modules.Sum(m => m.Length + 3) > 12_000)
                return Unavailable("The tracked Go module inventory exceeds the validator limit.");
            var dirs = modules.Select(module => ("src/" + module[..^"go.mod".Length]).TrimEnd('/')).ToArray();
            foreach (var dir in dirs)
            {
                var metadata = await _go.RunAsync(trial, ["-C", dir, "mod", "edit", "-json"], token);
                if (metadata.Overflow) return Unavailable("Go module metadata exceeded the validation limit.");
                if (metadata.ExitCode != 0) return Failure(metadata);
                CheckReplacements(metadata.Output, source, Path.GetFullPath(dir, trial));
            }
            var result = new MergeOrderCheck("passed", $"Go vet passed in all {modules.Length} tracked Go module(s).");
            foreach (var dir in dirs)
            {
                var vet = await _go.RunAsync(trial, ["-C", dir, "vet", "./..."], token);
                if (vet.ExitCode == 0 && !vet.Overflow) continue;
                var failure = Failure(vet);
                if (failure.Status != "checkFailed") return failure;
                result = failure;
            }
            return result;
        }
        catch (MergeOrderCleanupException) { CleanupUnconfirmed = true; throw; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { return new("notChecked", "The Go validation step exceeded its time limit."); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or Win32Exception or DecoderFallbackException or JsonException or UnauthorizedAccessException)
        {
            ct.ThrowIfCancellationRequested();
            return Unavailable(ex is InvalidDataException ? ex.Message : $"Could not read the pinned tree or run installed Go on {_go.Label}.");
        }
        finally
        {
            if (!CleanupUnconfirmed)
            {
                try { await MergeOrderGit.DeleteOwnedDirectoryAsync(trial); }
                catch (MergeOrderCleanupException) { CleanupUnconfirmed = true; throw; }
            }
        }
    }

    static void InitScratch(string path)
    {
        NativeFixSupervisor.SafePath(path);
        foreach (var child in new[] { "build-cache", "module-cache", "tmp", "home" })
            Directory.CreateDirectory(Path.Combine(path, child));
    }

    internal static void CheckReplacements(byte[] json, string source, string module)
    {
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("Replace", out var replacements) || replacements.ValueKind == JsonValueKind.Null) return;
        foreach (var replacement in replacements.EnumerateArray())
        {
            var target = replacement.GetProperty("New");
            if (target.TryGetProperty("Version", out var version) && !string.IsNullOrEmpty(version.GetString())) continue;
            var relative = target.GetProperty("Path").GetString();
            if (string.IsNullOrEmpty(relative) || relative.StartsWith('/') || relative.Contains('\\') || relative.Contains(':') ||
                relative.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
                throw new InvalidDataException("A Go module has a local replacement outside the disposable tracked tree.");
            var full = Path.GetFullPath(relative, module);
            if ((!full.Equals(source, StringComparison.Ordinal) && !full.StartsWith(source + Path.DirectorySeparatorChar, StringComparison.Ordinal)) ||
                !File.Exists(Path.Combine(full, "go.mod")))
                throw new InvalidDataException("A Go module has a local replacement outside the disposable tracked tree or missing from it.");
        }
    }

    MergeOrderCheck Failure(MergeOrderCommand result)
    {
        if (result.ExitCode == MergeOrderGo.TimedOut) return new("notChecked", "The Go validation step exceeded its time limit.");
        if (result.Overflow || result.ExitCode != 1 || PrerequisiteFailure.IsMatch(result.Error))
            return Unavailable($"Go could not complete offline validation on {_go.Label}. Check the installed toolchain and cached dependencies.");
        return new("checkFailed", "Go rejected at least one tracked module at the cumulative prefix tried.");
    }

    static MergeOrderCheck Unavailable(string detail) => new("unavailable", detail);
}

internal sealed class MergeOrderGo((string Backend, string? Distro) host, string? nativeSearchPath = null)
{
    internal const int TimedOut = 124;
    const int OutputLimit = 256 * 1024;
    string? _nativeGo;
    internal string Label => host.Backend == "wsl" ? $"WSL ({host.Distro})" : "Windows";

    internal static string? FindWindowsGo(string? searchPath)
    {
        foreach (var entry in (searchPath ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var directory = entry.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(directory) || directory.StartsWith(@"\\", StringComparison.Ordinal)) continue;
            var candidate = Path.Combine(directory, "go.exe");
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }
        return null;
    }

    internal Task<MergeOrderCommand> RunAsync(string directory, string[] args, CancellationToken ct)
    {
        if (host is ("wsl", { Length: > 0 } distro))
        {
            var receipt = Guid.NewGuid().ToString("N");
            return RunWslAsync(WslCommand(distro, directory, receipt, args), directory, receipt, ct);
        }
        if (host.Backend != "windows-native")
            return Task.FromResult(new MergeOrderCommand(125, [], "", false));
        var path = nativeSearchPath ?? Environment.GetEnvironmentVariable("PATH");
        _nativeGo ??= FindWindowsGo(path);
        if (_nativeGo is null) return Task.FromResult(new MergeOrderCommand(127, [], "", false));
        var info = WindowsCommand(_nativeGo, directory, args);
        return Task.Run(() =>
        {
            try
            {
                var (code, output, error, overflow) = NativeFixSupervisor.RunOwnedCommand(info, OutputLimit, ct);
                return new MergeOrderCommand(code, output, error, overflow);
            }
            catch (NativeFixSupervisor.CommandCleanupException ex) { throw new MergeOrderCleanupException(directory, ex); }
        }, ct);
    }

    internal static ProcessStartInfo WindowsCommand(string go, string directory, string[] args)
    {
        var info = CleanCommand(go, directory);
        var env = info.Environment;
        var home = Path.Combine(directory, "home");
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var cached = Path.Combine(userProfile, "go", "pkg", "mod", "cache", "download");
        env["PATH"] = Path.GetDirectoryName(go) + ";" + Environment.SystemDirectory;
        env["HOME"] = env["USERPROFILE"] = env["APPDATA"] = env["LOCALAPPDATA"] = home;
        env["TEMP"] = env["TMP"] = Path.Combine(directory, "tmp");
        env["GOCACHE"] = Path.Combine(directory, "build-cache");
        env["GOMODCACHE"] = Path.Combine(directory, "module-cache");
        env["GOPATH"] = Path.Combine(home, "go");
        env["GOPROXY"] = !string.IsNullOrEmpty(userProfile) && !cached.StartsWith(@"\\", StringComparison.Ordinal) && Directory.Exists(cached)
            ? new Uri(cached).AbsoluteUri : "off";
        foreach (var (key, value) in new (string, string)[] {
            ("GOENV", "off"), ("GOTOOLCHAIN", "local"), ("GOWORK", "off"), ("GOFLAGS", ""), ("GOSUMDB", "off"),
            ("GONOPROXY", "none"), ("GOVCS", "*:off"), ("GOAUTH", "off"), ("GOTELEMETRY", "off"),
            ("CGO_ENABLED", "0"), ("GOMAXPROCS", "2"),
        }) env[key] = value;
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return info;
    }

    static ProcessStartInfo CleanCommand(string executable, string directory)
    {
        var info = new ProcessStartInfo(executable) { WorkingDirectory = directory };
        info.Environment.Clear();
        foreach (var key in new[] { "SystemRoot", "SystemDrive", "WINDIR" })
            if (Environment.GetEnvironmentVariable(key) is { } value) info.Environment[key] = value;
        return info;
    }

    internal static ProcessStartInfo WslCommand(string distro, string directory, string receipt, string[] args)
    {
        var info = CleanCommand(WslCopilotRunTransport.WslExecutable, Environment.SystemDirectory);
        foreach (var arg in new[] { "--distribution", distro, "--cd", directory, "--exec",
            "/usr/bin/python3", "-I", "-S", "-c", WslSupervisor.Replace("\r\n", "\n"), receipt }.Concat(args))
            info.ArgumentList.Add(arg);
        return info;
    }

    internal static async Task<MergeOrderCommand> RunWslAsync(ProcessStartInfo info, string directory, string name, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var receipt = Path.Combine(directory, name);
        using var process = MergeOrderProcess.Start(info);
        var exit = process.WaitForExitAsync();
        using var drainLimit = new CancellationTokenSource();
        var stdout = MergeOrderProcess.DrainAsync(process.StandardOutput.BaseStream, OutputLimit, drainLimit.Token);
        var stderr = MergeOrderProcess.DrainAsync(process.StandardError.BaseStream, 64 * 1024, drainLimit.Token);
        var completed = Task.WhenAll(exit, stdout, stderr);
        try
        {
            try { await completed.WaitAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // EOF asks the Linux supervisor to stop/reap its children; the Windows launcher is not the owner.
                try { process.StandardInput.Close(); }
                catch (IOException) { /* The Linux exit receipt is still required if stdin broke. */ }
                await completed.WaitAsync(TimeSpan.FromSeconds(10));
                if (!File.Exists(receipt + ".done")) throw new MergeOrderCleanupException(directory);
                ct.ThrowIfCancellationRequested();
            }
            if (!File.Exists(receipt + ".done"))
            {
                if (File.Exists(receipt + ".started")) throw new MergeOrderCleanupException(directory);
                return new(125, [], "", false);
            }
            return new(process.ExitCode, stdout.Result.Bytes, Encoding.UTF8.GetString(stderr.Result.Bytes),
                stdout.Result.Overflow || stderr.Result.Overflow);
        }
        catch (TimeoutException ex) { throw new MergeOrderCleanupException(directory, ex); }
        catch (IOException ex) when (!File.Exists(receipt + ".done"))
        { throw new MergeOrderCleanupException(directory, ex); }
        finally
        {
            drainLimit.Cancel();
            MergeOrderProcess.Kill(process);
        }
    }

    // The supervisor owns Linux children independently of wsl.exe, even if the client disappears.
    const string WslSupervisor = """
        import ctypes, os, pathlib, pwd, select, shutil, signal, subprocess, sys, time

        def supervise():
            root = pathlib.Path.cwd()
            os.chdir("/")
            receipt = root / sys.argv[1]
            started = receipt.with_suffix(".started")
            done = receipt.with_suffix(".done")
            stopping = False
            def stop(*_):
                nonlocal stopping
                stopping = True
            for sig in (signal.SIGHUP, signal.SIGTERM, signal.SIGINT):
                signal.signal(sig, stop)
            with started.open("x"):
                pass
            if ctypes.CDLL(None).prctl(36, 1, 0, 0, 0) != 0: # PR_SET_CHILD_SUBREAPER
                with done.open("x"):
                    pass
                return 125
            user = pathlib.Path(pwd.getpwuid(os.getuid()).pw_dir)
            path = ":".join(dict.fromkeys([p for p in os.environ.get("PATH", "").split(":")
                if p.startswith("/") and not p.startswith("/mnt/")] +
                ["/usr/local/go/bin", str(user / "go/bin"), "/usr/local/bin", "/usr/bin", "/bin"]))
            go = shutil.which("go", path=path)
            if go is None:
                with done.open("x"):
                    pass
                return 127
            cached = user / "go/pkg/mod/cache/download"
            env = dict(PATH=str(pathlib.Path(go).parent) + ":/usr/bin:/bin", HOME=str(root / "home"),
                TMPDIR=str(root / "tmp"), GOCACHE=str(root / "build-cache"), GOMODCACHE=str(root / "module-cache"),
                GOPATH=str(root / "home/go"), GOPROXY=cached.as_uri() if cached.is_dir() else "off",
                GOENV="off", GOTOOLCHAIN="local", GOWORK="off", GOFLAGS="", GOSUMDB="off", GONOPROXY="none",
                GOVCS="*:off", GOAUTH="off", GOTELEMETRY="off", CGO_ENABLED="0", GOMAXPROCS="2")
            if stopping or select.select([0], [], [], 0)[0]:
                with done.open("x"):
                    pass
                return 124
            try:
                proc = subprocess.Popen([go, *sys.argv[2:]], cwd=root, env=env, stdin=subprocess.DEVNULL, start_new_session=True)
            except OSError:
                with done.open("x"):
                    pass
                return 125
            expired = False
            try:
                deadline = time.monotonic() + 75
                while not os.waitid(os.P_PID, proc.pid, os.WEXITED | os.WNOHANG | os.WNOWAIT):
                    if stopping or time.monotonic() >= deadline or select.select([0], [], [], 0.1)[0]:
                        expired = True
                        break
            finally:
                # The leader is not reaped until after killing the group, so its PGID cannot be reused.
                try:
                    os.killpg(proc.pid, signal.SIGKILL)
                except ProcessLookupError:
                    pass
                code = proc.wait(timeout=5)
                deadline = time.monotonic() + 5
                children = pathlib.Path(f"/proc/self/task/{os.getpid()}/children")
                while True:
                    try:
                        while os.waitpid(-1, os.WNOHANG)[0]:
                            pass
                    except ChildProcessError:
                        break
                    if time.monotonic() >= deadline:
                        return 125
                    for child in children.read_text().split():
                        try:
                            os.kill(int(child), signal.SIGKILL)
                        except ProcessLookupError:
                            pass
                    time.sleep(0.05)
            with done.open("x"):
                pass
            return 124 if expired else code if code in (0, 1) else 125

        sys.exit(supervise())
        """;
}
