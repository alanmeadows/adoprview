using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace AdoPrView;

internal sealed record MergeOrderCheck(string Status, string Detail);

internal interface IMergeOrderValidator
{
    Task<MergeOrderCheck> CheckAsync(string commit, CancellationToken ct);
}

internal sealed class MergeOrderDocker(MergeOrderGit git, string work, string image) : IMergeOrderValidator
{
    // The shell receives module paths only as positional arguments. No repository-controlled entrypoint or env.
    internal const string VetScript = """
        set -eu
        mkdir /work/src /work/cache /work/tmp || exit 20
        tar --extract --no-same-owner --no-same-permissions --file=- --directory=/work/src || exit 20
        command -v go >/dev/null && go version >/dev/null || exit 21
        result=0
        for module do
            dir=${module%go.mod}
            if (cd "/work/src/$dir" && go vet ./...) > /work/vet.log 2>&1; then
                continue
            fi
            if grep -Eiq \
                -e 'module lookup disabled|GOPROXY=off|requires go >=|requires go[0-9]|go: download go|go.sum entry|no such tool|C compiler .* not found|executable file not found|no space left on device|signal: killed|resource temporarily unavailable|failed to create new OS thread' \
                -e '^go: (could not create module cache|writing go\.mod cache): .*: (read-only file system|permission denied)$' \
                -e "(^|: )(mkdir|open|stat|lstat|read|readdir|unlink|remove|rename|access) \"?$GOMODCACHE(/[^[:cntrl:]]*)?\"?: (read-only file system|permission denied)$" \
                /work/vet.log; then
                result=21
            elif [ "$result" -eq 0 ]; then
                result=10
            fi
        done
        exit "$result"
        """;

    static readonly Regex ImageId = new(@"\Asha256:[0-9a-f]{64}\z", RegexOptions.CultureInvariant);
    internal static bool ValidImage(string? value) => value is not null && ImageId.IsMatch(value);
    const string Engine = "npipe:////./pipe/dockerDesktopLinuxEngine";
    readonly string _docker = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        "Docker", "Docker", "resources", "bin", "docker.exe");
    bool _ready;

    ProcessStartInfo Command(params string[] args)
    {
        var info = new ProcessStartInfo(_docker) { WorkingDirectory = work };
        foreach (var key in info.Environment.Keys.Where(k => k.StartsWith("DOCKER_", StringComparison.OrdinalIgnoreCase) ||
            k.StartsWith("BUILDKIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            info.Environment.Remove(key);
        foreach (var arg in new[] { "--config", work, "--host", Engine }.Concat(args)) info.ArgumentList.Add(arg);
        return info;
    }

    internal static string[] CreateArgs(string name, string image, string[] modules) =>
    [
        "create", "--pull=never", "--platform=linux/amd64", "--name", name,
        "--network=none", "--read-only", "--cap-drop=ALL", "--security-opt=no-new-privileges",
        "--user=65532:65532", "--cpus=1", "--memory=2g", "--memory-swap=2g", "--pids-limit=128",
        "--tmpfs", "/work:rw,nosuid,nodev,size=768m,mode=1777", "--log-driver=none",
        "--no-healthcheck", "-i",
        "-e", "PATH=/usr/local/go/bin:/usr/local/bin:/usr/bin:/bin",
        "-e", "HOME=/work", "-e", "TMPDIR=/work/tmp", "-e", "GOCACHE=/work/cache",
        "-e", "GOMODCACHE=/opt/merge-order/gomod", "-e", "GOENV=off", "-e", "GOTOOLCHAIN=local",
        "-e", "GOWORK=off", "-e", "GOFLAGS=", "-e", "GOPROXY=off", "-e", "GOSUMDB=off",
        "-e", "GOTELEMETRY=off", "-e", "HTTP_PROXY=", "-e", "HTTPS_PROXY=", "-e", "ALL_PROXY=",
        "--entrypoint", "/bin/sh", image, "-c", VetScript.Replace("\r\n", "\n", StringComparison.Ordinal), "merge-order", .. modules,
    ];

    public async Task<MergeOrderCheck> CheckAsync(string commit, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(75));
        try
        {
            if (!_ready)
            {
                if (!File.Exists(_docker)) return Unavailable("Docker Desktop's local Linux engine is not installed.");
                var inspection = await MergeOrderProcess.RunAsync(Command("image", "inspect", "--format",
                    "{{.Os}} {{.Architecture}} {{json .Config.Volumes}}", image), deadline.Token);
                if (inspection.ExitCode != 0 || inspection.Text is not ("linux amd64 null" or "linux amd64 {}"))
                    return Unavailable("Start Docker Desktop's Linux engine and preload the trusted Linux/amd64 image without declared volumes.");
                _ready = true;
            }
            var archive = Path.Combine(work, "tracked.tar");
            await using var input = new FileStream(archive, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 64 * 1024,
                FileOptions.Asynchronous | FileOptions.DeleteOnClose);
            var modules = await git.ExportTreeAsync(commit, input, deadline.Token);
            if (modules.Length == 0) return Unavailable("No tracked Go modules outside vendor or testdata.");
            if (modules.Length > 64 || modules.Sum(m => m.Length + 3) > 12_000)
                return Unavailable("The tracked Go module inventory exceeds the validator limit.");
            input.Position = 0;
            return await CheckContainerAsync(input, modules, deadline.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new("notChecked", "The validation step exceeded its time limit.");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or Win32Exception or DecoderFallbackException)
        {
            ct.ThrowIfCancellationRequested();
            return Unavailable(ex is InvalidDataException ? ex.Message : "The local validator could not read the tree or start Docker Desktop.");
        }
    }

    async Task<MergeOrderCheck> CheckContainerAsync(Stream input, string[] modules, CancellationToken ct)
    {
        var name = "adoprview-merge-order-" + Guid.NewGuid().ToString("N");
        var created = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            // Resolve the create receipt before honoring user cancellation. This phase never starts code.
            using var createLimit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            MergeOrderCommand create;
            try { create = await MergeOrderProcess.RunAsync(Command(CreateArgs(name, image, modules)), createLimit.Token); }
            catch (OperationCanceledException)
            {
                throw new InvalidOperationException($"Docker did not confirm creation of local validator container {name}. Check Docker Desktop before retrying.");
            }
            if (create.ExitCode != 0) return Unavailable("Docker could not create the isolated validator container.");
            created = true;
            var run = await MergeOrderProcess.RunAsync(Command("start", "-a", "-i", name), ct, input);
            var state = await MergeOrderProcess.RunAsync(Command("container", "inspect", "--format",
                "{{.State.Status}} {{.State.ExitCode}} {{.State.OOMKilled}}", name), ct);
            if (state.ExitCode != 0 || state.Text != $"exited {run.ExitCode} false")
                return Unavailable("Docker did not confirm a completed validator run without a resource failure.");
            return run.ExitCode switch
            {
                0 => new("passed", $"Go vet passed in all {modules.Length} tracked Go module(s)."),
                10 => new("checkFailed", "Go vet failed in at least one tracked Go module at the cumulative prefix tried."),
                21 => Unavailable("Go vet could not run with the preloaded toolchain, offline dependencies, or container resource limits."),
                _ => Unavailable("The container could not unpack or validate the tracked tree."),
            };
        }
        finally
        {
            await RemoveContainerAsync(name, created, token => MergeOrderProcess.RunAsync(Command("rm", "-f", "-v", name), token));
        }
    }

    internal static async Task RemoveContainerAsync(string name, bool created, Func<CancellationToken, Task<MergeOrderCommand>> remove)
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var failure = $"Could not confirm cleanup of local validator container {name}. Remove it before retrying.";
        MergeOrderCommand removed;
        try { removed = await remove(cleanup.Token); }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or Win32Exception)
        {
            throw new InvalidOperationException(failure, ex);
        }
        if (removed.ExitCode != 0 && (created || !removed.Error.Contains("No such container", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException(failure);
    }

    static MergeOrderCheck Unavailable(string detail) => new("unavailable", detail);
}
