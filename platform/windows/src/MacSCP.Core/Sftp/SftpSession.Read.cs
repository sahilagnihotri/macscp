using MacSCP.Core.Files;
using Tmds.Ssh;

namespace MacSCP.Core.Sftp;

public sealed partial class SftpSession
{
    /// <summary>Reads a file from <paramref name="from"/> to its end, as fast as <paramref name="take"/> accepts the pieces. They come in order.</summary>
    /// <param name="opened">Gets what was opened, before the first piece. May throw to stop.</param>
    public async Task ReadAsync(string remote, long from, Action<FileEntry> opened, Func<ReadOnlyMemory<byte>, ValueTask> take, CancellationToken ct = default)
    {
        var found = await LstatAsync(remote, ct).ConfigureAwait(false);
        if (found.Kind != FileKind.File) throw MacScpException.Local(found.Kind == FileKind.Symlink ? $"{remote} is a link, which is not followed" : $"{remote} is not a regular file");
        using var source = await RunAsync(remote, async (c, t) => await c.OpenFileAsync(remote, FileAccess.Read, null, t.Token).ConfigureAwait(false), ct).ConfigureAwait(false)
            ?? throw MacScpException.NoSuchFile(remote);
        opened(found);
        await PipelineAsync(remote, from, found.Size,
            async (offset, buffer, t) =>
            {
                int got = 0;
                while (got < buffer.Length)   // A server may answer with less than was asked for.
                {
                    int n = await source.ReadAtAsync(buffer[got..], offset + got, t).ConfigureAwait(false);
                    if (n == 0) throw MacScpException.Local($"{remote} ended early: got {offset + got} of {found.Size} bytes");
                    got += n;
                }
            },
            (_, buffer) => take(buffer), ct).ConfigureAwait(false);
    }
}
