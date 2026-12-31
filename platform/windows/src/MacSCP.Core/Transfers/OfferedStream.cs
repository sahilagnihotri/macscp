using System.Buffers;
using System.IO.Pipelines;
using MacSCP.Core.Files;

namespace MacSCP.Core.Transfers;

/// <summary>
/// One file of <see cref="OfferedFiles"/>, for a reader that waits for each piece. Reads ahead, but only a few megabytes,
/// so nothing more is fetched when the reader stops.
/// </summary>
public sealed class OfferedStream
{
    private const int Ahead = 4 << 20;
    private readonly OfferedFiles _files;
    private readonly OfferedItem _item;
    private readonly Lock _turn = new();   // One read or seek at a time. Stop does not take it, or it could not end a read that waits.
    private volatile Run? _run;
    private FileEntry? _opened;
    private long _position;

    internal OfferedStream(OfferedFiles files, OfferedItem item) => (_files, _item) = (files, item);

    public string Name => _item.Name;
    /// <summary>From the list until the file is open.</summary>
    public long Length => (_opened ?? _item.Entry).Size;
    public long Position { get { lock (_turn) return _position; } set { lock (_turn) { if (value == _position) return; Stop(); _position = value; } } }

    private sealed class Run
    {
        public readonly Pipe Pipe = new(new(pauseWriterThreshold: Ahead, resumeWriterThreshold: Ahead / 2, useSynchronizationContext: false));
        public readonly CancellationTokenSource Cancel = new();
        public readonly TaskCompletionSource Opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>Fills the whole buffer unless the file ends. For Windows a short answer means the end.</summary>
    public int Read(Span<byte> buffer)
    {
        lock (_turn)
        {
            using var _ = _files.Use();
            try
            {
                int got = 0;
                var run = _run ?? Start();
                run.Opened.Task.GetAwaiter().GetResult();   // Also for an empty file or buffer, so that a refusal is not taken for an empty file.
                while (got < buffer.Length && _position + got < Length)
                {
                    var piece = run.Pipe.Reader.ReadAsync().AsTask().GetAwaiter().GetResult();
                    var data = piece.Buffer.Slice(0, Math.Min(piece.Buffer.Length, buffer.Length - got));
                    if (data.IsEmpty && piece.IsCompleted) throw MacScpException.Local($"{_item.RemotePath} ended early");
                    data.CopyTo(buffer[got..]);
                    got += (int)data.Length;
                    run.Pipe.Reader.AdvanceTo(data.End);
                }
                _position += got;   // Only now: after an error the reader may ask for the same piece again.
                if (_position >= Length) { _files.Arrived(_item.RemotePath); }
                return got;
            }
            catch (Exception e)
            {
                Stop();
                if (e is MacScpException known) _files.Failed(_item.RemotePath, known);
                throw;
            }
        }
    }

    private Run Start()
    {
        var run = _run = new Run();
        _files.Reads(this, true);
        long from = _position;
        _ = Task.Run(() => FetchAsync(run, from));
        return run;
    }

    private async Task FetchAsync(Run run, long from)
    {
        var ct = run.Cancel.Token;
        Exception? error = null;
        try
        {
            var session = await _files.SessionAsync(ct).ConfigureAwait(false);
            try
            {
                await session.ReadAsync(_item.RemotePath, from, found =>
                {
                    // After a pause or a lost connection the rest must belong to the same file.
                    if (_opened is { } was && (was.Size != found.Size || was.Modified != found.Modified)) throw MacScpException.Local($"{_item.RemotePath} changed while it was read");
                    _opened = found;
                    run.Opened.TrySetResult();
                }, async data => await run.Pipe.Writer.WriteAsync(data, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
            }
            catch (MacScpException e) when (OfferedFiles.IsBroken(e) && !ct.IsCancellationRequested) { _files.Drop(session); throw; }
        }
        catch (Exception e) { error = ct.IsCancellationRequested ? new OperationCanceledException(ct) : e; }
        if (error is not null) run.Opened.TrySetException(error);
        _ = run.Opened.Task.Exception;   // Nobody may be waiting for it any more.
        await run.Pipe.Writer.CompleteAsync(error).ConfigureAwait(false);
        if (error is null) _files.Reads(this, false);
    }

    /// <summary>Ends the reading. The next read starts again at the same place.</summary>
    internal void Stop()
    {
        if (_run is not { } run) return;
        _run = null;
        _files.Reads(this, false);
        run.Cancel.Cancel();
    }
}
