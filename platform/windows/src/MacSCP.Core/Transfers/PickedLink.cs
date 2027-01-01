using MacSCP.Core.Files;

namespace MacSCP.Core.Transfers;

/// <param name="SourceFolder">Where the folder around the source really is, for the check that it is still the same one. Null when nobody knows.</param>
/// <param name="Refused">Why it is not transferred. It then only shows in the list.</param>
public sealed record PickedTransfer(TransferRequest Request, string? SourceFolder = null, string? Refused = null);

/// <summary>
/// A link that the user picked by itself stands for what it leads to. It is followed once, when it is picked, and the transfer
/// gets the real path. So nothing later in the transfer follows a link, and one that is changed meanwhile changes nothing.
/// Links that are found inside a folder are not picked by anyone and stay out.
/// </summary>
public static class PickedLink
{
    /// <summary>Turns a transfer of a link into one of its target, under the name of the link. Never throws for a link that cannot be used: the reason is in the result.</summary>
    /// <param name="request">A link or anything else, which comes back as it is.</param>
    /// <param name="source">The side the request reads from.</param>
    /// <param name="sourceFolder">Where the folder around the link was when the user saw the list. Null when that is not known.</param>
    public static async Task<PickedTransfer> FollowAsync(TransferRequest request, IFileSource source, string? sourceFolder = null, CancellationToken ct = default)
    {
        bool upload = request.Direction == TransferDirection.Upload;
        string link = upload ? request.LocalPath : request.RemotePath, name = source.LastComponent(link);
        PickedTransfer No(string why) => new(request, sourceFolder, why);
        try
        {
            if (await source.FindAsync(link, ct).ConfigureAwait(false) is not { Kind: FileKind.Symlink }) return new(request, sourceFolder);
            if (request.Move) return No("a link is not moved, because that would delete what it leads to. Copy it instead");
            // The rest of the way only sees the name of the target.
            if (!upload && WindowsNames.Problem(name) is { } problem) return No(problem);

            var around = await source.RealFolderAsync(source.Parent(link), ct).ConfigureAwait(false);
            if (sourceFolder is not null && around != sourceFolder) return No("the folder around the link was replaced meanwhile");
            string real;
            FileEntry? found;
            try
            {
                real = await source.RealFolderAsync(link, ct).ConfigureAwait(false);   // Gives the path of a file as well.
                found = await source.FindAsync(Plain(real), ct).ConfigureAwait(false);
            }
            catch (MacScpException e) when (e.Kind is ErrorKind.NoSuchFile or ErrorKind.Sftp or ErrorKind.Local) { return No("the link leads nowhere, or cannot be followed: " + e.Message); }
            switch (found?.Kind)
            {
                case null: return No($"the link leads nowhere: {Plain(real)} does not exist");
                case FileKind.Symlink: return No("where the link leads cannot be told");
                case FileKind.Other: return No($"the link leads to {Plain(real)}, which is not a regular file");
                case FileKind.Directory when Holds(real, around, source is LocalSource): return No($"the link leads to {Plain(real)}, a folder that contains the link itself");
            }
            // The top of a drive has no folder around it.
            var folder = source.Parent(real) is { Length: > 0 } parent ? parent : null;
            return new(request with { LocalPath = upload ? Plain(real) : request.LocalPath, RemotePath = upload ? request.RemotePath : real, IsDirectory = found.IsDirectory }, folder);
        }
        catch (MacScpException e) { return No(e.Message); }
    }

    private static bool Holds(string folder, string inside, bool here)
    {
        char slash = here ? '\\' : '/';
        return (inside.TrimEnd(slash) + slash).StartsWith(folder.TrimEnd(slash) + slash, here ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    // Windows gives real paths in a form that only some calls take. A path of a server never looks like that.
    private static string Plain(string path) => path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal) ? @"\\" + path[8..] : path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
}
