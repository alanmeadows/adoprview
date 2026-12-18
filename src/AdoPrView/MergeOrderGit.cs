using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace AdoPrView;

internal sealed record MergeOrderCommand(int ExitCode, byte[] Output, string Error, bool Overflow)
{
    public string Text => Encoding.UTF8.GetString(Output).Trim();
}

internal static class MergeOrderProcess
{
    internal static Process Start(ProcessStartInfo info)
    {
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        info.RedirectStandardInput = info.RedirectStandardOutput = info.RedirectStandardError = true;
        info.StandardInputEncoding = new UTF8Encoding(false);
        return Process.Start(info) ?? throw new IOException("Could not start the local merge-order process.");
    }

    internal static async Task<MergeOrderCommand> RunAsync(ProcessStartInfo info, CancellationToken ct, int outputLimit = 64 * 1024)
    {
        ct.ThrowIfCancellationRequested();
        using var process = Start(info);
        using var stop = ct.Register(() => Kill(process));
        var stdout = DrainAsync(process.StandardOutput.BaseStream, outputLimit, ct);
        var stderr = DrainAsync(process.StandardError.BaseStream, 64 * 1024, ct);
        try
        {
            process.StandardInput.Close();
            await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(ct));
            ct.ThrowIfCancellationRequested();
            return new(process.ExitCode, stdout.Result.Bytes, Encoding.UTF8.GetString(stderr.Result.Bytes),
                stdout.Result.Overflow || stderr.Result.Overflow);
        }
        finally
        {
            Kill(process);
            await process.WaitForExitAsync(CancellationToken.None);
        }
    }

    internal static void Kill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { /* Process exited between the check and Kill. */ }
    }

    internal static async Task<(byte[] Bytes, bool Overflow)> DrainAsync(Stream stream, int limit, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var block = new byte[16 * 1024];
        var overflow = false;
        int read;
        while ((read = await stream.ReadAsync(block, ct)) != 0)
        {
            var take = Math.Min(read, limit - (int)buffer.Length);
            buffer.Write(block, 0, take);
            overflow |= take != read;
        }
        return (buffer.ToArray(), overflow);
    }
}

internal interface IMergeOrderGit
{
    Task<bool> IsAncestorAsync(string before, string after, CancellationToken ct);
    Task<HashSet<string>> ChangedPathsAsync(string common, string head, CancellationToken ct);
    Task<MergeOrderTrial> MergeAsync(string tip, string head, string strategy, CancellationToken ct);
}

internal sealed record MergeOrderTrial(string? Commit, string Status, string? Detail = null);
internal sealed record MergeOrderExport(string[] Modules, int ExcludedSubmodules);

internal sealed class MergeOrderGit(string directory) : IMergeOrderGit
{
    const int MaxTreeBytes = 128 * 1024 * 1024;
    const int MaxBlobBytes = 16 * 1024 * 1024;
    const int MaxFiles = 20_000;
    static readonly UTF8Encoding Utf8 = new(false, true);
    static readonly Regex ObjectId = new(@"\A[0-9a-f]{40}\z", RegexOptions.CultureInvariant);

    internal static void DeleteOwnedDirectory(string path)
    {
        if (!Directory.Exists(path)) return;
        foreach (var entry in Directory.EnumerateFileSystemEntries(path, "*", new EnumerationOptions
        {
            RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint,
        }))
        {
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReadOnly) != 0) File.SetAttributes(entry, attributes & ~FileAttributes.ReadOnly);
        }
        Directory.Delete(path, recursive: true);
    }

    internal static async Task DeleteOwnedDirectoryAsync(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { DeleteOwnedDirectory(path); return; }
            catch (IOException ex) when (attempt < 12 && (ex.HResult & 0xFFFF) is 32 or 33 or 145)
            {
                // WSL/DrvFs can briefly retain directory handles after the Linux processes exit.
                await Task.Delay(100);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { throw new MergeOrderCleanupException(path, ex); }
        }
    }

    ProcessStartInfo Command(string[] args, string? authorization = null)
    {
        var info = new ProcessStartInfo("git.exe") { WorkingDirectory = directory };
        foreach (var key in info.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            info.Environment.Remove(key);
        info.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        info.Environment["HOME"] = directory;
        info.Environment["XDG_CONFIG_HOME"] = directory;
        info.Environment["GIT_CONFIG_GLOBAL"] = "NUL";
        info.Environment["GIT_ATTR_NOSYSTEM"] = "1";
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        info.Environment["GIT_NO_REPLACE_OBJECTS"] = "1";
        info.Environment["GIT_NO_LAZY_FETCH"] = "1";
        info.Environment["GIT_ALLOW_PROTOCOL"] = authorization is null ? "" : "https";
        foreach (var arg in new[] { "-c", "core.attributesFile=NUL", "-c", "core.hooksPath=NUL", "-c", "rerere.enabled=false",
            "-c", "maintenance.auto=false", "-c", "gc.auto=0", "-c", "credential.helper=", "-c", "user.name=Merge order",
            "-c", "user.email=merge-order@localhost", "-c", "commit.gpgSign=false" })
            info.ArgumentList.Add(arg);
        if (authorization is not null)
        {
            info.Environment["GIT_CONFIG_COUNT"] = "2";
            info.Environment["GIT_CONFIG_KEY_0"] = "http.https://dev.azure.com/.extraHeader";
            info.Environment["GIT_CONFIG_VALUE_0"] = $"Authorization: {authorization}";
            info.Environment["GIT_CONFIG_KEY_1"] = "http.followRedirects";
            info.Environment["GIT_CONFIG_VALUE_1"] = "false";
        }
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return info;
    }

    internal Task<MergeOrderCommand> RunAsync(string[] args, CancellationToken ct, int maxOutput = 64 * 1024) =>
        MergeOrderProcess.RunAsync(Command(args), ct, outputLimit: maxOutput);

    internal async Task InitAsync(CancellationToken ct)
    {
        var version = await RunAsync(["--version"], ct);
        var match = Regex.Match(version.Text, @"git version (\d+\.\d+)");
        if (!match.Success || !Version.TryParse(match.Groups[1].Value, out var parsed) || parsed < new Version(2, 38))
            throw new InvalidOperationException("Local merge checks require Git for Windows 2.38 or later.");
        if ((await RunAsync(["init", "--bare", "--template=", "--object-format=sha1"], ct)).ExitCode != 0)
            throw new IOException("Could not create the isolated bare Git repository.");
    }

    ProcessStartInfo FetchCommand(string url, string authorization, string[] pins, int firstPin = 0)
    {
        if (pins.Length == 0 || pins.Any(sha => !ObjectId.IsMatch(sha)) || !Uri.TryCreate(url, UriKind.Absolute, out var remote) ||
            remote.Scheme != "https" || remote.Host != "dev.azure.com" || !remote.IsDefaultPort || remote.UserInfo.Length != 0)
            throw new InvalidDataException("Git fetch requires a checked Azure DevOps HTTPS remote and a pinned SHA.");
        // Keep prior tips for negotiation in this repository. FETCH_HEAD alone isn't advertised as a have.
        var specs = pins.Select((sha, i) => $"+{sha}:refs/adoprview/pin-{firstPin + i}");
        return Command(["fetch", "--no-tags", "--no-auto-maintenance", "--no-recurse-submodules", "--", url, .. specs], authorization);
    }

    internal async Task<bool> FetchAsync(string url, string authorization, string sha, int pinIndex, CancellationToken ct,
        Func<ProcessStartInfo, CancellationToken, Task<MergeOrderCommand>>? fetch = null)
    {
        var command = FetchCommand(url, authorization, [sha], pinIndex);
        var result = fetch is null ? await MergeOrderProcess.RunAsync(command, ct) : await fetch(command, ct);
        if (result.ExitCode != 0) return false;
        var verified = await RunAsync(["rev-parse", "--verify", "FETCH_HEAD^{commit}"], ct);
        return verified.ExitCode == 0 && verified.Text == sha;
    }

    internal async Task FetchPinsAsync(string url, string authorization, string[] pins,
        Func<ProcessStartInfo, CancellationToken, Task<MergeOrderCommand>> fetch, CancellationToken ct)
    {
        var result = await fetch(FetchCommand(url, authorization, pins), ct);
        if (result.ExitCode != 0)
            throw new IOException("Git could not fetch the pinned commits. Check repository access and refresh.");
        var verified = await RunAsync(["rev-parse", .. pins.Select((_, i) => $"refs/adoprview/pin-{i}^{{commit}}")], ct);
        if (verified.ExitCode != 0 || verified.Overflow || !verified.Text.Split('\n', StringSplitOptions.TrimEntries).SequenceEqual(pins))
            throw new IOException("Git could not verify the fetched commits.");
    }

    internal async Task<bool> HasConflictsAsync(string target, string source, CancellationToken ct)
    {
        if (!ObjectId.IsMatch(target) || !ObjectId.IsMatch(source)) throw new InvalidDataException("Expected pinned Git commits.");
        var result = await MergeTreeAsync(target, source, ct);
        if (result.ExitCode == 1 && ObjectId.IsMatch(result.Text.Split('\n', 2)[0].TrimEnd('\r'))) return true;
        if (result.ExitCode == 0 && !result.Overflow && ObjectId.IsMatch(result.Text)) return false;
        throw new IOException("Git could not verify the merge of these commits.");
    }

    Task<MergeOrderCommand> MergeTreeAsync(string tip, string head, CancellationToken ct) =>
        RunAsync(["merge-tree", "--write-tree", "--no-messages", tip, head], ct);

    public async Task<bool> IsAncestorAsync(string before, string after, CancellationToken ct) =>
        (await RunAsync(["merge-base", "--is-ancestor", before, after], ct)).ExitCode switch
        {
            0 => true,
            1 => false,
            _ => throw new IOException("Could not determine ancestry in the isolated Git repository."),
        };

    public async Task<HashSet<string>> ChangedPathsAsync(string common, string head, CancellationToken ct)
    {
        var result = await RunAsync(["diff", "--no-ext-diff", "--no-textconv", "--no-renames", "--name-only", "-z", common, head, "--"], ct, 512 * 1024);
        // Missing or oversized inventories are only missing hints, never evidence of independent PRs.
        if (result.ExitCode != 0 || result.Overflow) return [];
        return Encoding.Latin1.GetString(result.Output).Split('\0', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
    }

    public async Task<MergeOrderTrial> MergeAsync(string tip, string head, string strategy, CancellationToken ct)
    {
        if (strategy == "noFastForward" && await IsAncestorAsync(head, tip, ct))
            return new(null, "alreadyIncluded");
        var result = await MergeTreeAsync(tip, head, ct);
        if (result.ExitCode == 1) return new(null, "conflict");
        if (result.ExitCode != 0 || result.Overflow || !ObjectId.IsMatch(result.Text))
            return new(null, "unverified");
        var changes = await RunAsync(["diff", "--raw", "-z", "--no-abbrev", "--no-ext-diff", "--no-textconv",
            "--no-renames", "--ignore-submodules=none", tip, result.Text, "--"], ct, 8 * 1024 * 1024);
        if (changes.ExitCode != 0 || changes.Overflow) return new(null, "unverified");
        var entries = Encoding.Latin1.GetString(changes.Output).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        if (entries.Length % 2 != 0) return new(null, "unverified");
        for (var i = 0; i < entries.Length; i += 2)
        {
            var fields = entries[i].Split(' ');
            if (fields.Length != 5 || fields[0].Length != 7 || fields[0][0] != ':' || fields[1].Length != 6 ||
                !ObjectId.IsMatch(fields[2]) || !ObjectId.IsMatch(fields[3]))
                return new(null, "unverified");
            if (fields[0] == ":160000" || fields[1] == "160000")
                return new(null, "unverified", "The candidate changes a submodule pin relative to the cumulative tip; submodule content is outside Go validation scope.");
        }
        if (strategy == "squash")
        {
            var previousTree = await RunAsync(["rev-parse", "--verify", tip + "^{tree}"], ct);
            if (previousTree.ExitCode != 0) return new(null, "unverified");
            if (previousTree.Text == result.Text) return new(null, "alreadyIncluded");
        }
        var parents = strategy switch
        {
            "squash" => new[] { "-p", tip },
            "noFastForward" => new[] { "-p", tip, "-p", head },
            _ => throw new ArgumentException("Unsupported merge-order strategy.", nameof(strategy)),
        };
        var commit = await RunAsync(["commit-tree", result.Text, .. parents, "-m", "Local merge-order simulation"], ct);
        return commit.ExitCode == 0 && ObjectId.IsMatch(commit.Text) ? new(commit.Text, "merged") : new(null, "unverified");
    }

    internal async Task<MergeOrderExport> ExportTreeAsync(string commit, string destination, CancellationToken ct)
    {
        var listing = await RunAsync(["ls-tree", "-rz", "--full-tree", commit], ct, 8 * 1024 * 1024);
        if (listing.ExitCode != 0 || listing.Overflow) throw new InvalidDataException("Could not read the pinned tree within the validation inventory limit.");
        var files = ParseTree(listing.Output);
        var modules = files.Where(file => !file.Submodule).Select(file => file.Path)
            .Where(path => path.Split('/')[^1] == "go.mod" &&
                !path.Split('/').SkipLast(1).Any(part => part is "vendor" or "testdata")).ToArray();
        var submodules = files.Where(file => file.Submodule).ToArray();
        if (submodules.Any(file => modules.Any(module => file.Path.StartsWith(module[..^"go.mod".Length], StringComparison.Ordinal))))
            throw new InvalidDataException("A submodule is inside a tracked Go module; its content cannot be validated.");
        destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        if (Directory.Exists(destination)) throw new InvalidDataException("The disposable tracked tree already exists.");
        Directory.CreateDirectory(destination);
        var directories = new HashSet<string>(StringComparer.Ordinal) { destination };
        void CreateTrackedDirectory(string path)
        {
            if (directories.Contains(path)) return;
            CreateTrackedDirectory(Path.GetDirectoryName(path)!);
            if (Directory.Exists(path))
                throw new InvalidDataException("Tracked directories collide on the validation filesystem.");
            Directory.CreateDirectory(path);
            directories.Add(path);
        }
        using var blobs = MergeOrderProcess.Start(Command(["cat-file", "--batch"]));
        using var stop = ct.Register(() => MergeOrderProcess.Kill(blobs));
        var stderr = MergeOrderProcess.DrainAsync(blobs.StandardError.BaseStream, 8192, ct);
        try
        {
            await using var source = new BufferedStream(blobs.StandardOutput.BaseStream);
            using var requests = blobs.StandardInput;
            requests.NewLine = "\n";
            var remaining = MaxTreeBytes;
            var header = new byte[96];
            var single = new byte[1];
            foreach (var (path, id, submodule) in files)
            {
                if (submodule) continue;
                await requests.WriteLineAsync(id.AsMemory(), ct);
                await requests.FlushAsync(ct);
                var length = 0;
                while (true)
                {
                    await source.ReadExactlyAsync(single, ct);
                    if (single[0] == '\n') break;
                    if (length == header.Length) throw new InvalidDataException("Git returned an invalid blob header.");
                    header[length++] = single[0];
                }
                var fields = Encoding.ASCII.GetString(header, 0, length).Split(' ');
                if (fields.Length != 3 || fields[0] != id || fields[1] != "blob" ||
                    !int.TryParse(fields[2], out var size) || size < 0 || size > MaxBlobBytes || size > remaining)
                    throw new InvalidDataException("Tracked content exceeds validation's file or tree size limit.");
                remaining -= size;
                var data = new byte[size];
                await source.ReadExactlyAsync(data, ct);
                await source.ReadExactlyAsync(single, ct);
                if (single[0] != '\n') throw new InvalidDataException("Git returned incomplete blob data.");
                var target = Path.Combine(destination, path);
                CreateTrackedDirectory(Path.GetDirectoryName(target)!);
                await using var file = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, true);
                await file.WriteAsync(data, ct);
            }
            requests.Close();
            await blobs.WaitForExitAsync(ct);
            if (blobs.ExitCode != 0) throw new IOException("Could not read tracked Git content.");
        }
        finally
        {
            MergeOrderProcess.Kill(blobs);
            await blobs.WaitForExitAsync(CancellationToken.None);
            await stderr;
        }
        return new(modules, submodules.Length);
    }

    internal static (string Path, string Id, bool Submodule)[] ParseTree(byte[] raw)
    {
        var records = Utf8.GetString(raw).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        if (records.Length > MaxFiles) throw new InvalidDataException("Tracked tree exceeds validation's file count limit.");
        var result = new (string, string, bool)[records.Length];
        var paths = new Dictionary<string, (string Spelling, bool Directory)>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < records.Length; i++)
        {
            var record = records[i];
            var tab = record.IndexOf('\t');
            if (tab == -1) throw new InvalidDataException("Invalid Git tree entry.");
            var fields = record[..tab].Split(' ');
            var path = record[(tab + 1)..];
            if (fields.Length != 3 || !ObjectId.IsMatch(fields[2]) ||
                !((fields[1] == "blob" && fields[0] is "100644" or "100755") || (fields[1] == "commit" && fields[0] == "160000")))
                throw new InvalidDataException("Validation does not extract symlinks or other unsupported tracked file types.");
            var parts = path.Split('/');
            if (path.Length > 1024 || parts.Length > 64 || parts.Any(p => !SafePathComponent(p)))
                throw new InvalidDataException("Validation found a tracked path that cannot be safely extracted.");
            var length = 0;
            for (var j = 0; j < parts.Length; j++)
            {
                length += parts[j].Length;
                var prefix = path[..length++];
                var directory = j < parts.Length - 1;
                if (!paths.TryAdd(prefix, (prefix, directory)) &&
                    (!directory || paths[prefix] != (prefix, true)))
                    throw new InvalidDataException("Validation found case-colliding tracked paths or a file/directory collision.");
                if (paths.Count > MaxFiles * 4) throw new InvalidDataException("Tracked tree exceeds validation's path inventory limit.");
            }
            result[i] = (path, fields[2], fields[0] == "160000");
        }
        return result;
    }

    static readonly Regex WindowsAlias = new(@"~[0-9]|^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[0-9¹²³]|LPT[0-9¹²³]) *(?:\.|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    static bool SafePathComponent(string part) =>
        part.Length is > 0 and <= 255 && !part.EndsWith('.') && !part.EndsWith(' ') &&
        !part.Equals(".git", StringComparison.OrdinalIgnoreCase) && !WindowsAlias.IsMatch(part) &&
        !part.Any(c => char.IsControl(c) || c is '\\' or ':' or '<' or '>' or '"' or '|' or '?' or '*');
}
