using System.Diagnostics;
using System.Formats.Tar;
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

    internal static async Task<MergeOrderCommand> RunAsync(ProcessStartInfo info, CancellationToken ct,
        Stream? input = null, int outputLimit = 64 * 1024)
    {
        ct.ThrowIfCancellationRequested();
        using var process = Start(info);
        using var stop = ct.Register(() => Kill(process));
        var stdout = DrainAsync(process.StandardOutput.BaseStream, outputLimit, ct);
        var stderr = DrainAsync(process.StandardError.BaseStream, 64 * 1024, ct);
        async Task SendAsync()
        {
            using var pipe = process.StandardInput.BaseStream;
            if (input is not null)
                try { await input.CopyToAsync(pipe, ct); }
                catch (IOException) when (!ct.IsCancellationRequested)
                {
                    await process.WaitForExitAsync(ct);
                    if (process.ExitCode == 0) throw;
                }
        }
        try
        {
            await Task.WhenAll(SendAsync(), stdout, stderr, process.WaitForExitAsync(ct));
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

internal sealed record MergeOrderTrial(string? Commit, string Status);

internal sealed class MergeOrderGit(string directory) : IMergeOrderGit
{
    internal const int ArchiveBytes = 128 * 1024 * 1024;
    const int MaxBlobBytes = 16 * 1024 * 1024;
    const int MaxFiles = 20_000;
    static readonly UTF8Encoding Utf8 = new(false, true);
    static readonly Regex ObjectId = new(@"\A[0-9a-f]{40}\z", RegexOptions.CultureInvariant);

    internal static void DeleteOwnedDirectory(string path)
    {
        if (!Directory.Exists(path)) return;
        foreach (var file in Directory.EnumerateFiles(path, "*", new EnumerationOptions
        {
            RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint,
        }))
        {
            var attributes = File.GetAttributes(file);
            if ((attributes & FileAttributes.ReadOnly) != 0) File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
        }
        Directory.Delete(path, recursive: true);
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
            throw new InvalidOperationException("Merge-order analysis requires Git for Windows 2.38 or later.");
        if ((await RunAsync(["init", "--bare", "--template=", "--object-format=sha1"], ct)).ExitCode != 0)
            throw new IOException("Could not create the isolated bare Git repository.");
    }

    internal async Task<bool> FetchAsync(string url, string authorization, string sha, CancellationToken ct)
    {
        if (!ObjectId.IsMatch(sha) || !Uri.TryCreate(url, UriKind.Absolute, out var remote) ||
            remote.Scheme != "https" || remote.Host != "dev.azure.com" || !remote.IsDefaultPort || remote.UserInfo.Length != 0)
            throw new InvalidDataException("Git fetch requires a checked Azure DevOps HTTPS remote and a pinned SHA.");
        var fetch = await MergeOrderProcess.RunAsync(Command(
            ["fetch", "--no-tags", "--no-auto-maintenance", "--no-recurse-submodules", "--", url, sha], authorization), ct);
        if (fetch.ExitCode != 0) return false;
        var verified = await RunAsync(["rev-parse", "--verify", "FETCH_HEAD^{commit}"], ct);
        return verified.ExitCode == 0 && verified.Text == sha;
    }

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
        var result = await RunAsync(["merge-tree", "--write-tree", "--no-messages", tip, head], ct);
        if (result.ExitCode == 1) return new(null, "conflict");
        if (result.ExitCode != 0 || result.Overflow || !ObjectId.IsMatch(result.Text))
            return new(null, "unverified");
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

    internal async Task<string[]> ExportTreeAsync(string commit, Stream destination, CancellationToken ct)
    {
        var listing = await RunAsync(["ls-tree", "-rz", "--full-tree", commit], ct, 8 * 1024 * 1024);
        if (listing.ExitCode != 0 || listing.Overflow) throw new InvalidDataException("Tracked tree exceeds the archive inventory limit.");
        var files = ParseTree(listing.Output);
        using var blobs = MergeOrderProcess.Start(Command(["cat-file", "--batch"]));
        using var stop = ct.Register(() => MergeOrderProcess.Kill(blobs));
        var stderr = MergeOrderProcess.DrainAsync(blobs.StandardError.BaseStream, 8192, ct);
        try
        {
            using var tar = new TarWriter(destination, TarEntryFormat.Pax, leaveOpen: true);
            await using var source = new BufferedStream(blobs.StandardOutput.BaseStream);
            using var requests = blobs.StandardInput;
            requests.NewLine = "\n";
            var remaining = ArchiveBytes;
            var header = new byte[96];
            var single = new byte[1];
            foreach (var (path, id, executable) in files)
            {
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
                using var stream = new MemoryStream(data, writable: false);
                await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, path)
                {
                    DataStream = stream, Mode = (UnixFileMode)(executable ? 493 : 420),
                }, ct);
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
        return files.Select(file => file.Path).Where(path => path.Split('/')[^1] == "go.mod" &&
            !path.Split('/').SkipLast(1).Any(part => part is "vendor" or "testdata")).ToArray();
    }

    internal static (string Path, string Id, bool Executable)[] ParseTree(byte[] raw)
    {
        var records = Utf8.GetString(raw).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        if (records.Length > MaxFiles) throw new InvalidDataException("Tracked tree exceeds validation's file count limit.");
        var result = new (string, string, bool)[records.Length];
        for (var i = 0; i < records.Length; i++)
        {
            var record = records[i];
            var tab = record.IndexOf('\t');
            if (tab == -1) throw new InvalidDataException("Invalid Git tree entry.");
            var fields = record[..tab].Split(' ');
            var path = record[(tab + 1)..];
            if (fields.Length != 3 || fields[1] != "blob" || fields[0] is not ("100644" or "100755") || !ObjectId.IsMatch(fields[2]))
                throw new InvalidDataException("Validation does not extract symlinks, submodules, or other non-regular tracked files.");
            if (path.Length > 1024 || path.Any(c => char.IsControl(c) || c == '\\') ||
                path.Split('/').Any(p => p is "" or "." or ".." || p.Equals(".git", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Validation found a tracked path that cannot be safely extracted.");
            result[i] = (path, fields[2], fields[0] == "100755");
        }
        return result;
    }
}
