using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using MacSCP.Core.Files;

namespace MacSCP.Core.Transfers;

/// <summary>Whose transfers they are. They come back only after a login to the same server as the same user.</summary>
public sealed record TransferOwner(string Host, int Port, string Username)
{
    internal bool Is(TransferOwner other) => string.Equals(Host, other.Host, StringComparison.OrdinalIgnoreCase) && Port == other.Port && Username == other.Username;
}

/// <summary>
/// Keeps the unfinished transfers of one queue in a file, for the next login to the same server. Each queue has its own file and an
/// open lock beside it. Windows closes the lock when the app ends in any way, so a file without one belongs to nobody, and the next
/// login takes it over. Two running copies of the app never write the same file.
/// The file holds paths, never a secret. It is written at most once a second, and not for progress.
/// </summary>
public sealed class KeptTransfers : IAsyncDisposable
{
    internal const int FormatVersion = 1;

    // Shapes of their own, so that a change in the queue cannot silently change what an old file means. Every value has to be there:
    // a missing folder would read as "not known", and the check that needs it would be left out.
    internal sealed record Stamp(long Size, DateTimeOffset Modified);
    internal sealed record Target(string Name, FileKind Kind, long Size, DateTimeOffset Modified, int Permissions, int? Uid, int? Gid);
    internal sealed record Job(Guid Id, Guid Root, Guid Batch, TransferDirection Direction, string Local, string Remote, bool Directory, bool Move, Stamp? Replaces,
        string? TargetFolder, string? SourceFolder, string? DestinationName, Target? Replaced, bool Failed, string? Reason, long Total, long Done);
    internal sealed record Content(int Version, string Host, int Port, string Username, IReadOnlyList<Job> Jobs, IReadOnlyList<Job> MovedFolders);

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
    };

    private readonly string _folder, _path;
    private readonly TransferOwner _owner;
    private readonly TransferQueue _queue;
    private readonly Func<TransferRequest, bool> _keep;
    private readonly CancellationTokenSource _stop = new();
    private readonly FileStream? _lock;
    private readonly TaskCompletionSource<IReadOnlyList<string>> _taken = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _work;
    private long _saved = -1;

    /// <param name="keep">Says no for transfers that mean nothing in another run.</param>
    public KeptTransfers(string folder, TransferOwner owner, TransferQueue queue, Func<TransferRequest, bool>? keep = null)
    {
        (_folder, _owner, _queue, _keep) = (folder, owner, queue, keep ?? (_ => true));
        _path = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".json");
        try { Directory.CreateDirectory(folder); _lock = Lock(_path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        IsWorking = _lock is not null;
        _work = Task.Run(WorkAsync);
    }

    /// <summary>False when the last attempt to write failed, so nothing should be promised.</summary>
    public bool IsWorking { get; private set => Volatile.Write(ref field, value); }

    /// <summary>Ends when the transfers of earlier runs are in the queue. Files that could not be read were moved aside, and are named here.</summary>
    public Task<IReadOnlyList<string>> Taken => _taken.Task;

    /// <summary>Call after the queue has ended, so that the file says how far it came.</summary>
    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        await _work.ConfigureAwait(false);
        // Another copy of the app may be looking at the file just now.
        for (int i = 0; _lock is not null && !Save() && i < 10; i++) await Task.Delay(100).ConfigureAwait(false);
        _lock?.Dispose();
    }

    private async Task WorkAsync()
    {
        try { _taken.SetResult(_lock is null ? [] : TakeOver()); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _taken.SetResult([]); }
        var pause = TimeSpan.FromSeconds(1);
        while (_lock is not null)
        {
            try { await Task.Delay(pause, _stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            var start = Stopwatch.GetTimestamp();
            Save();
            // With a very long list, writing takes a twentieth of the time at most.
            pause = TimeSpan.FromSeconds(Math.Max(1, 20 * Stopwatch.GetElapsedTime(start).TotalSeconds));
        }
    }

    // ---- writing

    private bool Save()
    {
        if (_queue.Revision == _saved) return true;
        var (revision, jobs, folders) = _queue.Unfinished();
        jobs = [.. jobs.Where(j => _keep(j.Request))];
        try
        {
            if (jobs.Count == 0) File.Delete(_path);
            else
            {
                var roots = jobs.Select(j => j.Root).ToHashSet();
                var content = new Content(FormatVersion, _owner.Host, _owner.Port, _owner.Username, [.. jobs.Select(Pack)], [.. folders.Where(f => roots.Contains(f.Root)).Select(Pack)]);
                var fresh = Path.ChangeExtension(_path, ".tmp");
                using (var file = new FileStream(fresh, FileMode.Create, FileAccess.Write, FileShare.None)) { JsonSerializer.Serialize(file, content, Json); file.Flush(flushToDisk: true); }
                File.Move(fresh, _path, overwrite: true);
            }
            _saved = revision;
            return IsWorking = true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return IsWorking = false; }
    }

    // ---- taking over

    // Nobody else can open it, because only deleting is shared.
    private static FileStream Lock(string path) => new(Path.ChangeExtension(path, ".lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.Delete, 1, FileOptions.DeleteOnClose);

    private List<string> TakeOver()
    {
        var damaged = new List<string>();
        foreach (var path in Directory.GetFiles(_folder, "*.json").Order(StringComparer.Ordinal))
        {
            if (path.Equals(_path, StringComparison.OrdinalIgnoreCase) || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out _)) continue;
            FileStream? mine = null;
            try
            {
                // First without the lock, so that a login to another server does not find its file taken.
                var seen = Read(path, out bool broken);
                if (seen is null ? !broken : !Owner(seen).Is(_owner)) continue;
                mine = Lock(path);
                var content = Read(path, out broken);   // Again: until now it could change, or another app could take it.
                if (broken)
                {
                    var aside = Path.ChangeExtension(path, ".damaged");
                    File.Move(path, aside, overwrite: true);
                    damaged.Add(aside);
                }
                if (content is null || !_queue.Restore(content.Jobs.Select(Unpack), content.MovedFolders.Select(Unpack))) continue;
                // The own file first. Ended in between, both have them, and the next login takes each only once.
                if (!Save()) continue;
                File.Delete(path);
                File.Delete(Path.ChangeExtension(path, ".tmp"));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // In use by a running app, or just gone.
            finally { mine?.Dispose(); }
        }
        return damaged;
    }

    private static TransferOwner Owner(Content c) => new(c.Host, c.Port, c.Username);

    /// <summary>Null when it is gone, damaged or from a newer version. That one is left alone.</summary>
    private static Content? Read(string path, out bool damaged)
    {
        damaged = false;
        byte[] bytes;
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            bytes = new byte[file.Length];
            file.ReadExactly(bytes);
        }
        catch (FileNotFoundException) { return null; }
        try
        {
            using (var any = JsonDocument.Parse(bytes))
                if (any.RootElement is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int version) && version > FormatVersion) return null;
            if (JsonSerializer.Deserialize<Content>(bytes, Json) is { Version: FormatVersion } content && content.Jobs.Concat(content.MovedFolders).All(IsPossible)) return content;
        }
        catch (JsonException) { }
        damaged = true;
        return null;
    }

    private static bool IsPossible(Job? j) => j is not null && Path.IsPathFullyQualified(j.Local) && j.Remote is ['/', ..] && j.DestinationName is not ("" or "." or "..") && j.DestinationName?.AsSpan().ContainsAny('/', '\0') != true
        && (j.Direction == TransferDirection.Upload || j.DestinationName is null || WindowsNames.Problem(j.DestinationName) is null);

    private static Job Pack(TransferJob j) => new(j.Id, j.Root, j.Batch, j.Request.Direction, j.Request.LocalPath, j.Request.RemotePath, j.Request.IsDirectory, j.Request.Move,
        j.Request.Replaces is { } s ? new(s.Size, s.Modified) : null, j.Request.TargetFolder, j.SourceFolder, j.DestinationName,
        j.Replaced is { } r ? new(r.Name, r.Kind, r.Size, r.Modified, r.Permissions, r.Owner?.Uid, r.Owner?.Gid) : null, j.State == TransferState.Failed, j.Reason, j.TotalBytes, j.BytesDone);

    private static TransferJob Unpack(Job j) => new(j.Id, new(j.Direction, j.Local, j.Remote, j.Directory, j.Move, j.Replaces is { } s ? new(s.Size, s.Modified) : null, j.TargetFolder))
    {
        Root = j.Root, Batch = j.Batch, SourceFolder = j.SourceFolder, DestinationName = j.DestinationName, Reason = j.Reason, TotalBytes = j.Total, BytesDone = j.Done, IsLeftOver = true,
        State = j.Failed ? TransferState.Failed : TransferState.Paused,
        Replaced = j.Replaced is { } r ? new(r.Name, r.Kind, r.Size, r.Modified, r.Permissions, r is { Uid: { } uid, Gid: { } gid } ? (uid, gid) : null) : null,
    };
}
