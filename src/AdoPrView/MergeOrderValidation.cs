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
    Task<MergeOrderCheck> PrepareAsync(CancellationToken ct);
    Task<MergeOrderCheck> CheckAsync(string commit, CancellationToken ct);
}

internal sealed class MergeOrderCleanupException(string path, Exception? inner = null) : InvalidOperationException(
    $"Could not confirm merge-order validator cleanup. No ranks were assigned; temporary files were retained at {path}.", inner);

internal sealed class MergeOrderLocal(MergeOrderGit git, string work, (string Backend, string? Distro) host,
    string? nativeSearchPath = null, int timeoutMinutes = AppSettings.DefaultMergeOrderGoTimeoutMinutes) : IMergeOrderValidator
{
    readonly MergeOrderGo _go = new(host, nativeSearchPath);
    bool _cgoEnabled;
    internal bool CleanupUnconfirmed { get; private set; }

    static readonly Regex PrerequisiteFailure = new(
        @"module lookup disabled|GOPROXY=off|reading file:|requires go >=|requires go[0-9]|go: download go|go.sum entry|no such tool|C compiler .* not found|executable file not found|no space left on device|signal: killed|resource temporarily unavailable|failed to create new OS thread|permission denied",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex GoVersion = new(@"^go version go(\d+\.\d+)", RegexOptions.CultureInvariant);
    static readonly Regex InvalidWindowsDirectory = new(
        @"(?:^|: )fork/exec [A-Z]:\\.+\.exe: The directory name is invalid\.$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex MissingCachedDependency = new(
        @"reading file:[^\r\n]*(?:The system cannot find the file specified\.|no such file or directory)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public async Task<MergeOrderCheck> PrepareAsync(CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            InitScratch(work);
            var version = await _go.RunAsync(work, ["version"], limit.Token);
            if (version.ExitCode == 125 && host.Backend == "wsl")
                return Unavailable($"Could not start the validator in {_go.Label}. Check access to the temporary Windows directory, util-linux unshare, GNU timeout, and permission to create user/PID namespaces.");
            var match = GoVersion.Match(version.Text);
            if (version.ExitCode != 0 || version.Overflow || !match.Success)
                return Unavailable($"Could not run installed Go on {_go.Label}. Check that Go is on that host's PATH.");
            if (!Version.TryParse(match.Groups[1].Value, out var installed) || installed < new Version(1, 20))
                return Unavailable($"Install Go 1.20 or later on {_go.Label} for merge-order validation.");
            var cgo = await _go.RunAsync(work, ["env", "CGO_ENABLED"], limit.Token);
            if (cgo.ExitCode != 0 || cgo.Overflow || cgo.Text is not ("0" or "1"))
                return Unavailable($"Could not determine installed Go's cgo default on {_go.Label}.");
            _cgoEnabled = cgo.Text == "1";
            return new("passed", "");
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
        var budget = TimeSpan.FromMinutes(timeoutMinutes);
        var elapsed = Stopwatch.StartNew();
        limit.CancelAfter(budget);
        var token = limit.Token;
        var stage = "exporting the pinned tree (module count not yet known)";
        int RemainingSeconds() => Math.Max(1, (int)Math.Ceiling((budget - elapsed.Elapsed).TotalSeconds));
        var trial = Path.Combine(work, Guid.NewGuid().ToString("N"));
        var source = Path.Combine(trial, "src");
        try
        {
            InitScratch(trial);
            var tree = await git.ExportTreeAsync(commit, source, token);
            var modules = tree.Modules;
            if (modules.Length == 0) return Unavailable("No tracked Go modules outside vendor or testdata.");
            if (modules.Length > 64 || modules.Sum(m => m.Length + 3) > 12_000)
                return Unavailable("The tracked Go module inventory exceeds the validator limit.");
            var dirs = modules.Select(module => ("src/" + module[..^"go.mod".Length]).TrimEnd('/')).ToArray();
            string Module(int i) => $"module {i + 1} of {dirs.Length}" +
                (Regex.IsMatch(modules[i], @"^[a-zA-Z0-9_./-]{1,120}$") ? $" ({modules[i]})" : "");
            for (var i = 0; i < dirs.Length; i++)
            {
                stage = "reading metadata for " + Module(i);
                var dir = dirs[i];
                var metadata = await _go.RunAsync(trial, ["-C", dir, "mod", "edit", "-json"], token, RemainingSeconds());
                if (metadata.ExitCode != 0) return Failure(metadata, stage);
                if (metadata.Overflow) return Unavailable("Go module metadata exceeded the validation limit.");
                CheckReplacements(metadata.Output, source, Path.GetFullPath(dir, trial));
            }
            var result = new MergeOrderCheck("passed", $"Go vet passed in all {modules.Length} tracked Go module(s)." +
                (tree.ExcludedSubmodules == 0 ? "" : $" Excluded {tree.ExcludedSubmodules} unrelated submodule(s); their content was not fetched or validated."));
            for (var i = 0; i < dirs.Length; i++)
            {
                var dir = dirs[i];
                if (!_cgoEnabled)
                {
                    // Discover files Go would include with cgo, without compiling anything or altering the vet environment.
                    stage = "checking cgo for " + Module(i);
                    var cgo = await _go.ListCgoPackagesAsync(trial, dir, token, RemainingSeconds());
                    if (cgo.ExitCode != 0 || cgo.Overflow) return Failure(cgo, stage);
                    if (cgo.Text.Length != 0)
                        return Unavailable($"Installed Go has cgo disabled on {_go.Label}, but packages need cgo. Install the C compiler expected by Go on that host's PATH.");
                }
                stage = "vetting " + Module(i);
                var vet = await _go.RunAsync(trial, ["-C", dir, "vet", "./..."], token, RemainingSeconds());
                if (vet.ExitCode == 0 && !vet.Overflow) continue;
                return Failure(vet, stage);
            }
            token.ThrowIfCancellationRequested();
            return result;
        }
        catch (MergeOrderCleanupException) { CleanupUnconfirmed = true; throw; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { return TimedOut(stage); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or Win32Exception or DecoderFallbackException or JsonException or UnauthorizedAccessException)
        {
            ct.ThrowIfCancellationRequested();
            if (token.IsCancellationRequested) return TimedOut(stage);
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

    MergeOrderCheck TimedOut(string stage) => new("notChecked",
        $"Go validation timed out after {timeoutMinutes} min on {_go.Label} while {stage}. " +
        (timeoutMinutes < 60 ? "Increase the per-step timeout in Settings > Analyze merge order and retry."
            : "Check the selected host's performance before retrying at the maximum timeout."));

    internal MergeOrderCheck Failure(MergeOrderCommand command, string stage)
    {
        if (command.ExitCode == MergeOrderGo.TimedOut) return TimedOut(stage);
        MergeOrderCheck Rejected() => new("checkFailed", $"Go failed while {stage} on {_go.Label}. Reproduce with go vet ./... in that module.");
        var invalidDirectory = false;
        var missingDependency = false;
        var prerequisite = false;
        // Go can report independent package failures in either order. A host error excuses only its own line.
        foreach (var line in command.Error.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith("# ", StringComparison.Ordinal) || line.StartsWith("go: downloading ", StringComparison.Ordinal) ||
                line.StartsWith("go get ", StringComparison.Ordinal) || line.StartsWith("go mod download ", StringComparison.Ordinal))
                continue;
            if (host.Backend == "windows-native" && InvalidWindowsDirectory.IsMatch(line)) invalidDirectory = true;
            else if (MissingCachedDependency.IsMatch(line)) missingDependency = true;
            else if (PrerequisiteFailure.IsMatch(line)) prerequisite = true;
            else if (command.ExitCode == 1) return Rejected();
        }
        if (invalidDirectory)
            return Unavailable($"Windows could not launch a Go tool while {stage}: invalid directory. Check temporary path lengths or select a configured WSL host.");
        if (missingDependency)
            return Unavailable($"A dependency was missing from the offline Go cache on {_go.Label} while {stage}. Populate that host's Go download cache and retry.");
        if (command.Overflow || command.ExitCode != 1 || prerequisite)
            return Unavailable($"Go could not finish {stage} on {_go.Label}. Check the installed toolchain, C compiler prerequisites, and cached dependencies.");
        return Rejected();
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

    static MergeOrderCheck Unavailable(string detail) => new("unavailable", detail);
}

internal sealed class MergeOrderGo((string Backend, string? Distro) host, string? nativeSearchPath = null)
{
    internal const int TimedOut = 124;
    const int OutputLimit = 256 * 1024;
    string? _nativeGo;
    internal string Label => host.Backend == "wsl" ? $"WSL ({host.Distro})" : "Windows";

    static IEnumerable<string> WindowsPath(string? searchPath)
    {
        foreach (var entry in (searchPath ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var directory = entry.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(directory) || directory.StartsWith(@"\\", StringComparison.Ordinal)) continue;
            yield return directory;
        }
    }

    internal static string? FindWindowsGo(string? searchPath) =>
        WindowsPath(searchPath).Select(directory => Path.Combine(directory, "go.exe")).FirstOrDefault(File.Exists) is { } go
            ? Path.GetFullPath(go) : null;

    internal Task<MergeOrderCommand> ListCgoPackagesAsync(string directory, string module, CancellationToken ct, int watchdogSeconds) =>
        RunAsync(directory, ["-C", module, "list", "-deps", "-test",
            "-f", "{{if and (not .Standard) .CgoFiles}}cgo{{end}}", "./..."], ct, watchdogSeconds, probeCgo: true);

    internal Task<MergeOrderCommand> RunAsync(string directory, string[] args, CancellationToken ct, int watchdogSeconds = 20, bool probeCgo = false)
    {
        if (host is ("wsl", { Length: > 0 } distro))
        {
            var receipt = Guid.NewGuid().ToString("N");
            return RunWslAsync(WslCommand(distro, directory, receipt, args, watchdogSeconds, probeCgo), directory, receipt, ct);
        }
        if (host.Backend != "windows-native")
            return Task.FromResult(new MergeOrderCommand(125, [], "", false));
        var path = nativeSearchPath ?? Environment.GetEnvironmentVariable("PATH");
        _nativeGo ??= FindWindowsGo(path);
        if (_nativeGo is null) return Task.FromResult(new MergeOrderCommand(127, [], "", false));
        var info = WindowsCommand(_nativeGo, directory, args, path, probeCgo);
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

    internal static ProcessStartInfo WindowsCommand(string go, string directory, string[] args, string? searchPath = null, bool probeCgo = false)
    {
        var info = CleanCommand(go, directory);
        var env = info.Environment;
        var home = Path.Combine(directory, "home");
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var cached = Path.Combine(userProfile, "go", "pkg", "mod", "cache", "download");
        env["PATH"] = string.Join(Path.PathSeparator, new[] { Path.GetDirectoryName(go)!, Environment.SystemDirectory }
            .Concat(WindowsPath(searchPath)).Distinct(StringComparer.OrdinalIgnoreCase));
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
            ("GOMAXPROCS", "2"),
        }) env[key] = value;
        if (probeCgo) env["CGO_ENABLED"] = "1";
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

    internal static ProcessStartInfo WslCommand(string distro, string directory, string receipt, string[] args, int watchdogSeconds, bool probeCgo = false)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(watchdogSeconds, 1);
        var info = CleanCommand(WslCopilotRunTransport.WslExecutable, Environment.SystemDirectory);
        foreach (var arg in new[] { "--distribution", distro, "--cd", directory, "--exec",
            "/bin/sh", "-c", WslSupervisor.Replace("\r\n", "\n"), "adoprview-merge-order", receipt, probeCgo ? "probe" : "vet",
            WslNamespace.Replace("\r\n", "\n"), watchdogSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture) }.Concat(args))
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

    // unshare waits for PID 1; when PID 1 exits the kernel kills/reaps the whole namespace, including new process groups.
    const string WslSupervisor = """
        root=$PWD receipt=$PWD/$1 mode=$2 namespace=$3 seconds=$4
        shift 4
        cd / || exit 125
        (set -C; : > "$receipt.started") || exit 125
        finish() { (set -C; : > "$receipt.done") || exit 125; exit "$1"; }
        [ -x /usr/bin/unshare ] && [ -x /usr/bin/timeout ] || finish 125
        /usr/bin/timeout --foreground 1 /bin/true >/dev/null 2>&1 || finish 125
        path= savedIFS=$IFS
        IFS=:
        set -f
        for dir in $PATH; do
            case "$dir" in /mnt/*) ;; /*) path="${path:+$path:}$dir";; esac
        done
        IFS=$savedIFS
        path="${path:+$path:}/usr/local/go/bin:$HOME/go/bin:/usr/local/bin:/usr/bin:/bin"
        go=$(PATH="$path" command -v go) || finish 127
        case "$go" in /*) [ -x "$go" ] || finish 127;; *) finish 127;; esac
        cache=$HOME/go/pkg/mod/cache/download
        proxy=off
        case "$cache" in
            *[!a-zA-Z0-9._~/-]*) ;;
            /*) if [ -d "$cache" ]; then proxy="file://$cache"; fi;;
        esac
        set -- "$go" "$@"
        if [ "$mode" = probe ]; then set -- CGO_ENABLED=1 "$@"; fi
        /usr/bin/unshare --map-current-user --pid --fork --kill-child=SIGKILL -- /usr/bin/env -i \
            PATH="$path" HOME="$root/home" TMPDIR="$root/tmp" GOCACHE="$root/build-cache" GOMODCACHE="$root/module-cache" \
            GOPATH="$root/home/go" GOPROXY="$proxy" GOENV=off GOTOOLCHAIN=local GOWORK=off GOFLAGS= GOSUMDB=off GONOPROXY=none \
            GOVCS='*:off' GOAUTH=off GOTELEMETRY=off GOMAXPROCS=2 \
            /bin/sh -c "$namespace" adoprview-go "$root" "$seconds" "$@"
        status=$?
        case "$status" in
            0|124) finish "$status";;
            10) finish 1;;
            1|125|126|127) finish 125;;
            *) exit 125;;
        esac
        """;

    const string WslNamespace = """
        [ "$$" -eq 1 ] || exit 125
        cd "$1" || exit 125
        seconds=$2
        shift 2
        trap 'exit 124' USR1 HUP INT TERM
        exec 3<&0
        # A closed Windows-side stdin and an independent Linux deadline both stop PID 1.
        (/usr/bin/timeout --foreground "$seconds" /bin/sh -c 'IFS= read -r ignored'; kill -USR1 1) <&3 &
        /usr/bin/env "$@" </dev/null 3<&- &
        wait "$!"
        case "$?" in 0) exit 0;; 1) exit 10;; *) exit 125;; esac
        """;
}
