using MacSCP.Core;
using MacSCP.Core.Files;
using MacSCP.Core.Sftp;
using MacSCP.Core.Sites;
using MacSCP.Core.Transfers;

namespace MacSCP.App.Models;

/// <summary>One tab: this PC on the left, one server on the right, and the queue between them.</summary>
public sealed partial class MainModel : Observable
{
    private readonly IDialogs _dialogs;
    private readonly ILocalRemover _remover;
    private readonly RememberingPrompter _prompter;
    private readonly HashSet<PaneModel> _toRefresh = [];
    private SftpSession? _session;
    private CancellationTokenSource? _connecting;
    private ConnectionSettings? _settings;
    private SessionOpener? _opener;   // Everything that needs a connection gets it here, so that a one time code is asked for only once.

    public MainModel(Profile profile, IDialogs dialogs, ILocalRemover remover, SynchronizationContext ui, string? home = null, Action<string, string>? startEditor = null)
    {
        (Profile, _dialogs, _remover, _prompter) = (profile, dialogs, remover, new(dialogs, profile.Trusted));
        Transfers = new(ui);
        Edits = new(profile, dialogs, Transfers, startEditor);
        Transfers.Ended += OnEnded;
        Local.Attach(new LocalSource(remover, home));
        Local.IsActive = true;
        Active = Local;
        Remote.ConnectionLost += _ => IsLost = _session is not null;
    }

    public Profile Profile { get; }
    public PaneModel Local { get; } = new(Side.Local);
    public PaneModel Remote { get; } = new(Side.Remote);
    public TransfersModel Transfers { get; }
    public EditsModel Edits { get; }
    public Site? Site { get; private set { if (Set(ref field, value)) { Raise(nameof(WindowTitle)); Raise(nameof(TabTitle)); } } }
    public string WindowTitle => Site is null ? "MacSCP" : $"{Site.Name} | MacSCP";
    public string TabTitle => Site?.Name ?? "Not connected";
    public bool IsConnected { get; private set => Set(ref field, value); }
    public bool IsConnecting { get; private set => Set(ref field, value); }
    /// <summary>The connection broke. The pane still shows the last folder and offers to connect again.</summary>
    public bool IsLost { get; private set => Set(ref field, value); }

    public PaneModel Active
    {
        get;
        set
        {
            if (field == value) return;
            field?.IsActive = false;
            field = value;
            value.IsActive = true;
            Raise();
        }
    } = null!;

    public PaneModel Other(PaneModel pane) => pane == Local ? Remote : Local;

    // ---- connecting

    /// <summary>Longer in the tests, which share the PC with other work.</summary>
    internal static TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <param name="secret">Null looks in the saved secrets and asks when there is none.</param>
    /// <param name="keep">The site is saved, so a secret typed later can be saved with it.</param>
    public async Task<bool> ConnectAsync(Site site, string? secret, bool keep)
    {
        if (IsConnecting) return false;
        using var mine = Begin(site.Name);
        try
        {
            string? reason = null;
            if (secret is null && keep) secret = Try(() => Profile.Sites.Secret(site));
            for (;;)
            {
                bool save = false;
                if (string.IsNullOrEmpty(secret) && (site.Auth == SiteAuth.Password || reason is not null))
                {
                    if (_dialogs.AskSecret(site, reason, keep) is not { } answer) return false;
                    (secret, save) = answer;
                }
                SftpSession? session = null;
                SessionOpener? opener = null;
                try
                {
                    var settings = site.ToConnection(secret, _prompter) with { ConnectTimeout = ConnectTimeout, LoginPrompter = _dialogs, ServerSays = Listen(), KnownHostsPath = Profile.KnownHosts, SystemKnownHostsPath = Profile.SystemKnownHosts };
                    opener = new(settings);
                    session = await opener.OpenAsync(mine.Token);
                    await CloseAsync();
                    mine.Token.ThrowIfCancellationRequested();
                    if (site.Auth == SiteAuth.Password && session.AskedPassword) save = false;   // The server may have refused the one typed here.
                    (_session, _opener, _settings, Site, _folder) = (session, opener, settings, site, "");
                    (session, opener) = (null, null);
                    if (save) Try(() => { Profile.Sites.Update(site, secret); return ""; });
                    break;
                }
                catch (Exception e) when (mine.IsCancellationRequested && e is OperationCanceledException or MacScpException) { return false; }
                catch (MacScpException e) when (e.Kind == ErrorKind.LoginCancelled) { return false; }
                // After questions of the server it may have been one of those answers, and the user had several tries.
                catch (MacScpException e) when (e.Kind == ErrorKind.AuthenticationFailed && site.Auth != SiteAuth.Agent && opener?.AsksUser != true) { (reason, secret) = (e.Message, null); }
                catch (MacScpException e) { _dialogs.Error($"Cannot connect to {site.Host}", e.Message); return false; }
                finally
                {
                    if (session is not null) await session.DisposeAsync();
                    if (opener is not null) await opener.DisposeAsync();
                }
            }
            Transfers.Attach(new TransferQueue(_opener.OpenAsync, _dialogs, remover: _remover));
            _ = KeepTransfersAsync(site, Transfers.Queue!);
            AttachRemote(site);
            if (site.LocalDirectory.Length > 0) await Local.GoToTypedAsync(site.LocalDirectory).WaitAsync(mine.Token);   // A drive can be as silent as a server.
            if (site.RemoteDirectory.Length == 0 || !await Remote.GoToTypedAsync(site.RemoteDirectory).WaitAsync(mine.Token))
            {
                var problem = Remote.Error;
                if (await Remote.HomeAsync().WaitAsync(mine.Token)) Remote.Error = problem;
            }
            if (mine.IsCancellationRequested) return false;
            Active = Remote;
            return true;
        }
        catch (OperationCanceledException) when (mine.IsCancellationRequested) { return false; }
        finally { End(); }
    }

    private void AttachRemote(Site site)
    {
        Remote.Attach(new RemoteSource(_session!, $"{site.Username}@{(site.Port != 22 && site.Host.Contains(':') ? $"[{site.Host}]" : site.Host)}" + (site.Port == 22 ? "" : $":{site.Port}")));
        (IsConnected, IsLost) = (true, false);
    }

    private T? Try<T>(Func<T?> action) where T : class
    {
        try { return action(); }
        catch (MacScpException e) { _dialogs.Error("Windows Credential Manager", e.Message); return null; }
    }

    /// <summary>After the connection was lost. The queue goes on with its own connections.</summary>
    public async Task<bool> ReconnectAsync()
    {
        if (_opener is not { } opener || Site is not { } site || IsConnecting) return false;
        using var mine = Begin(site.Name);
        SftpSession? session = null;
        try
        {
            session = await opener.OpenAsync(mine.Token);
            mine.Token.ThrowIfCancellationRequested();
            (_session, session) = (session, _session);   // The old one is closed at the end.
            var path = _folder = Remote.Path.Length > 0 ? Remote.Path : _folder;
            AttachRemote(site);
            return await Remote.GoAsync(path).WaitAsync(mine.Token) || await Remote.HomeAsync().WaitAsync(mine.Token);
        }
        catch (Exception e) when (mine.IsCancellationRequested && e is OperationCanceledException or MacScpException) { return false; }
        catch (MacScpException e) when (e.Kind == ErrorKind.LoginCancelled) { return false; }
        catch (MacScpException e) { _dialogs.Error($"Cannot connect to {site.Host}", e.Message); return false; }
        finally
        {
            End();
            if (session is not null) await session.DisposeAsync();
        }
    }

    /// <summary>False when the user would rather let the transfers finish.</summary>
    public bool ConfirmLeaving(string action) => ConfirmLeaving([this], _dialogs, action);

    public static bool ConfirmLeaving(IEnumerable<MainModel> sessions, IDialogs dialogs, string action)
    {
        var all = sessions.ToList();
        bool unfinished = all.Exists(s => s.Transfers.IsUnfinished), dragged = all.Exists(s => s.IsCopyingOut);
        var edits = all.SelectMany(s => s.Edits.Rows).ToList();
        var warning = EditsModel.Warning(edits);
        if (!unfinished && !dragged && warning is null) return true;
        var open = edits.Count == 1 ? $"\"{edits[0].Name}\" is open in an editor" : $"{edits.Count:N0} files are open in an editor";
        // The first one is the title.
        List<(string Title, string Text)> reasons = [];
        if (unfinished) reasons.Add(("Transfers are not finished", AfterLeaving(all)));
        if (dragged) reasons.Add(("Dragged files are still being copied", "The copy stops now, and what has not arrived must be dragged again."));
        if (warning is not null) reasons.Add((open, warning));
        return dialogs.Confirm(reasons[0].Title, string.Join("\n\n", [reasons[0].Text, .. reasons.Skip(1).Select(r => $"{r.Title}. {r.Text}")]), action, danger: unfinished || dragged || edits.Exists(EditsModel.IsUnsent));
    }

    public async Task DisconnectAsync()
    {
        _connecting?.Cancel();   // Or a connection that is just being made would stay open with nobody to close it.
        await CloseAsync();
        Active = Local;
    }

    private async Task CloseAsync()
    {
        var (queue, session, opener, edits) = (Transfers.Queue, _session, _opener, Edits.Rows.ToList());   // A new login may open files before the old queue has ended.
        (_session, _opener, _settings, Site) = (null, null, null, null);
        (IsConnected, IsLost) = (false, false);
        Transfers.Attach(null);
        Remote.Attach(null);
        var dragged = EndOffersAsync();
        var kept = _kept;
        _kept = null;
        if (queue is not null) await queue.DisposeAsync();
        if (kept is not null) await kept.DisposeAsync();   // After the queue, so that it says how far each one came.
        _listIsLost |= kept is { IsLost: true };
        Edits.End(edits);   // After the queue, which may still read a copy.
        await dragged;
        if (session is not null) await session.DisposeAsync();
        if (opener is not null) await opener.DisposeAsync();
        if (!IsQuitting) TellLostLists([this], _dialogs);
    }

    // ---- transfers

    /// <summary>Queues rows of one pane for the other side.</summary>
    /// <param name="folder">Where to, when it is not the folder the other pane shows.</param>
    public bool Transfer(PaneModel from, IReadOnlyList<Row> rows, string? folder = null, bool move = false)
    {
        var to = Other(from);
        rows = [.. rows.Where(r => !r.IsParent)];
        if (rows.Count == 0 || !from.IsInFolder || !to.IsInFolder || Transfers.Queue is not { } queue) return false;
        if (!IsListed(to, folder, out var listedTo)) return false;
        folder ??= to.Path;
        // A question may follow, and a folder that is still loading can show up behind it. So everything is read now.
        var (source, target, here, listed) = (from.Source!, to.Source!, from.Path, from.ListedFolder);
        if (move && !_dialogs.Confirm(Ask("Move", rows), $"{(rows.Count == 1 ? "It goes" : "They go")} to {folder}. Each original is deleted once its copy is complete.", "Move")) return false;
        // Two of these would be one file here, and the second would replace the first.
        var twice = from.Side == Side.Remote ? rows.GroupBy(r => r.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).ToList() : [];
        if (twice.Count > 0)
        {
            _dialogs.Error("Some names are the same on Windows", $"{string.Join(", ", twice[0].Select(r => $"\"{r.Name}\""))} differ only in upper and lower case. Copy them one at a time, or rename one first.");
            return false;
        }
        return Transfers.Add(queue, source, rows.Select(r =>
        {
            string original = source.Join(here, r.Name), copy = target.Join(folder, r.Name);
            return (from.Side == Side.Local ? new TransferRequest(TransferDirection.Upload, original, copy, r.Entry.IsDirectory, move, TargetFolder: listedTo)
                                            : new TransferRequest(TransferDirection.Download, copy, original, r.Entry.IsDirectory, move, TargetFolder: listedTo), r.IsLink);
        }), listed, move || from.Side == Side.Local);   // What is deleted or sent out must come from the folder the list shows.
    }

    /// <summary>Whether a pane shows a folder that something is dropped on, and where it really was when the list was read.</summary>
    /// <param name="listed">Null when it is not known, and for a link: that may lead anywhere, and the user sees that it is one.</param>
    private static bool IsListed(PaneModel to, string? folder, out string? listed)
    {
        listed = to.ListedFolder;
        if (folder is null) return true;
        var row = to.Rows.FirstOrDefault(r => (r.IsParent ? to.Source!.Parent(to.Path) : to.Source!.Join(to.Path, r.Name)) == folder);
        if (row is null || folder == LocalSource.Drives)
        {
            to.Error = row is null ? "Nothing was copied, because the folder it was dropped on is not in the list any more." : "Nothing was copied. Open a drive first.";
            return false;
        }
        listed = row.IsParent ? to.ListedParent : row.IsLink || listed is null ? null : to.Source!.Join(listed, row.Name);
        return true;
    }

    /// <summary>Files dropped from Explorer.</summary>
    public bool Upload(IEnumerable<string> paths, string? folder = null)
    {
        if (Transfers.Queue is not { } queue || !Remote.IsInFolder) return false;
        if (!IsListed(Remote, folder, out var listedTo)) return false;
        var requests = paths.Select(p => new TransferRequest(TransferDirection.Upload, p, PosixPath.Join(folder ?? Remote.Path, Local.Source!.LastComponent(p)), System.IO.Directory.Exists(p), TargetFolder: listedTo))
                            .Where(r => PosixPath.IsSafeName(PosixPath.LastComponent(r.RemotePath)) && !r.RemotePath.EndsWith(":\\")).ToList();
        return Transfers.Add(queue, Local.Source!, requests.Select(r => (r, new System.IO.FileInfo(r.LocalPath).Attributes.HasFlag(System.IO.FileAttributes.ReparsePoint))), null, false);
    }

    // Shows what arrived, or what a move took away, in the folder on screen. Many ends in a row cause one refresh.
    private void OnEnded(TransferJob job)
    {
        Edits.Ended(job);
        if (job.State is not (TransferState.Done or TransferState.Failed)) return;
        bool up = job.Request.Direction == TransferDirection.Upload;
        Note(Remote, job.Request.RemotePath, up || job.Request.Move);
        Note(Local, job.Request.LocalPath, !up || job.Request.Move);

        void Note(PaneModel pane, string path, bool changed)
        {
            if (!changed || pane.Source is not { } s || !(s.Parent(path) == pane.Path || path == pane.Path) || !_toRefresh.Add(pane)) return;
            _ = RefreshSoonAsync(pane);
        }
    }

    private async Task RefreshSoonAsync(PaneModel pane)
    {
        await Task.Delay(300);
        _toRefresh.Remove(pane);
        if (!pane.IsBusy && !(pane == Remote && IsLost)) await pane.RefreshAsync();
    }

    // ---- editing and synchronising

    /// <param name="choose">Asks for the program, even when one is remembered.</param>
    public async Task EditAsync(PaneModel pane, Row row, bool choose = false)
    {
        if (row.IsParent || row.Entry.IsDirectory || !pane.IsInFolder) return;
        if (pane.Source is not RemoteSource source) { Edits.EditHere(pane.Source!.Join(pane.Path, row.Name), choose); return; }
        var (path, folder) = (pane.Path, pane.RealPath);
        if (await RunAsync(pane, $"Cannot edit \"{row.Name}\"", () => EnsureSameAsync(source, path, folder))) await Edits.EditThereAsync(source, folder, row, choose);
    }

    /// <summary>Marks on both sides what the other does not have, or has differently.</summary>
    public void Compare()
    {
        if (!CanCompare) return;
        var (here, there) = Core.Sync.FolderSync.Differences(Entries(Local), Entries(Remote));
        Local.Mark(here); Remote.Mark(there);
        if (here.Count + there.Count == 0) _dialogs.Error("No differences", "Both lists show the same names, sizes and times. What is inside folders was not compared. Synchronise does that.");
        static IEnumerable<FileEntry> Entries(PaneModel p) => p.Rows.Where(r => !r.IsParent).Select(r => r.Entry);
    }

    public bool CanCompare => Local.IsInFolder && Remote.IsInFolder && !IsLost;

    public void Synchronise() { if (CanCompare) _dialogs.Synchronise(new(this, _dialogs, (LocalSource)Local.Source!, Remote.Source!)); }

    // ---- file commands

    private static string Ask(string verb, IReadOnlyList<Row> rows) => rows.Count == 1 ? $"{verb} \"{rows[0].Name}\"?" : $"{verb} {rows.Count:N0} items?";

    private static string? NameProblem(PaneModel pane, string name)
    {
        if (pane.Side == Side.Local) return WindowsNames.Problem(name);
        return PosixPath.IsSafeName(name) ? null : "a name cannot be empty, \".\" or \"..\", or contain a slash";
    }

    public async Task NewFolderAsync(PaneModel pane)
    {
        if (!pane.IsInFolder) return;
        var (source, path, folder) = (pane.Source!, pane.Path, pane.RealPath);
        if (_dialogs.AskText("New folder", "Name", "", "Create", n => NameProblem(pane, n)) is not { } name) return;
        if (await RunAsync(pane, $"Cannot create \"{name}\"", async () => { await EnsureSameAsync(source, path, folder); await source.MakeDirectoryAsync(source.Join(folder, name)); })) await ShowAsync(pane, path, name);
    }

    public async Task RenameAsync(PaneModel pane, Row row)
    {
        if (row.IsParent || !pane.IsInFolder) return;
        var (source, path, folder) = (pane.Source!, pane.Path, pane.RealPath);
        if (_dialogs.AskText("Rename", $"New name for \"{row.Name}\"", row.Name, "Rename", n => NameProblem(pane, n)) is not { } name || name == row.Name) return;
        if (await RunAsync(pane, $"Cannot rename \"{row.Name}\"", async () => { await EnsureSameAsync(source, path, folder); await source.RenameAsync(source.Join(folder, row.Name), source.Join(folder, name)); })) await ShowAsync(pane, path, name);
    }

    private static Task ShowAsync(PaneModel pane, string path, string name) => pane.Path == path ? pane.RefreshAsync(name) : Task.CompletedTask;

    private const int MaxNamed = 8;

    public async Task DeleteAsync(PaneModel pane, IReadOnlyList<Row> rows)
    {
        rows = [.. rows.Where(r => !r.IsParent)];
        if (rows.Count == 0 || !pane.IsInFolder) return;
        var (source, path, folder) = (pane.Source!, pane.Path, pane.RealPath);
        bool folders = rows.Any(r => r.Entry.IsDirectory);
        var text = (folders ? "Folders are deleted with everything in them. " : "") + (pane.Side == Side.Local ? "Files go to the Recycle Bin." : "The server has no recycle bin, so this cannot be undone.");
        // A folder directly below a root goes only when the question named it in full. Too many to name are refused by the source.
        List<string> tops = (pane.Side == Side.Local ? System.IO.Path.GetPathRoot(folder) == folder : folder == "/") ? [.. rows.Where(r => r.Entry.IsDirectory).Select(r => source.Join(folder, r.Name))] : [];
        if (tops.Count > MaxNamed) tops = [];
        if (tops.Count > 0) text = $"At the top of {(pane.Side == Side.Local ? "the drive" : "the server")}:\n{string.Join("\n", tops)}\n\n{text}";
        // While a folder is emptied, someone who can write next to it could swap it for a link. DEFER(M1-rmrf-race)
        if (folders && source is RemoteSource && await IsSharedAsync(source, folder)) text += SharedWarning;
        if (!_dialogs.Confirm(Ask("Delete", rows), text, "Delete", danger: true)) return;

        var failed = new List<string>();
        foreach (var row in rows)
        {
            var target = source.Join(folder, row.Name);
            try { await EnsureSameAsync(source, path, folder); await (row.Entry.IsDirectory ? source.RemoveRecursiveAsync(target, namedInFull: tops.Contains(target)) : source.RemoveFileAsync(target)); }
            catch (MacScpException e)
            {
                failed.Add(e.Message);
                if (e.Kind is ErrorKind.Ssh or ErrorKind.NotConnected) { pane.Report(e); break; }
            }
        }
        if (failed.Count > 0) _dialogs.Error(failed.Count == 1 ? "Not everything was deleted" : $"{failed.Count:N0} items were not deleted", string.Join("\n", failed.Take(8)) + (failed.Count > 8 ? "\n..." : ""));
        if (pane.Path == path && !IsLost) await pane.RefreshAsync();
    }

    /// <summary>Notices a folder on the server that was swapped for a link since it was listed.</summary>
    private static async Task EnsureSameAsync(IFileSource source, string path, string folder)
    {
        if (source is RemoteSource && await source.RealFolderAsync(path) != folder) throw MacScpException.Local("The folder is no longer the one the list shows. Refresh and look again.");
    }

    internal const string SharedWarning = "\n\nOther users of the server can write to this folder. If one of them replaces files while the delete runs, it can reach files elsewhere.";

    /// <summary>Whether someone else can put a link into the folder. The server refuses changes in a folder of another user, but not for root.</summary>
    internal static async Task<bool> IsSharedAsync(IFileSource source, string path)
    {
        try
        {
            return await source.FindAsync(path) is { } e && ((e.Permissions & 0x12) != 0   // octal 022
                || source is RemoteSource { Session.Settings.Username: "root" } && e.Owner is { Uid: not 0 });
        }
        catch (MacScpException) { return true; }   // Not known, so better ask.
    }

    public async Task PropertiesAsync(PaneModel pane, IReadOnlyList<Row> rows)
    {
        rows = [.. rows.Where(r => !r.IsParent)];
        if (rows.Count == 0 || !pane.IsInFolder) return;
        var (source, path, folder) = (pane.Source!, pane.Path, pane.RealPath);
        var first = rows[0].Entry;
        string? link = null;
        if (rows.Count == 1 && first.Kind == FileKind.Symlink)
            link = source is RemoteSource r ? await ReadLinkAsync(r, source.Join(path, first.Name)) : new System.IO.FileInfo(source.Join(path, first.Name)).LinkTarget;
        // Changing the rights of a link would change the file it points at, so links are left out.
        var targets = pane.Side == Side.Remote ? rows.Where(x => !x.IsLink).ToList() : [];
        var kinds = first.Kind switch { FileKind.Directory => "Folder", FileKind.Symlink => "Link", FileKind.File => "File", _ => "Special file" };
        var answer = _dialogs.Properties((rows.Count == 1
            ? new FileProperties(first.Name, pane.PathText, kinds, first.Kind == FileKind.File ? $"{Format.Size(first.Size)} ({first.Size:N0} bytes)" : "", Format.Time(first.Modified), link, targets.Count > 0 ? first.Permissions : null)
            : new($"{rows.Count:N0} items", pane.PathText, "", Format.Size(rows.Sum(x => x.Entry.Size)), "", null, targets.Count > 0 ? targets[0].Entry.Permissions : null))
            with { Measure = Measurer(source, folder, rows), HasInside = targets.Exists(t => t.Entry.IsDirectory) });
        if (answer is not { Mode: var mode, Inside: var inside } || source is not RemoteSource remote) return;
        bool shared = inside && await IsSharedAsync(remote, folder);
        if (inside) foreach (var t in targets.Where(t => t.Entry.IsDirectory)) shared = shared || await IsSharedAsync(remote, source.Join(folder, t.Name));
        if (shared && !_dialogs.Confirm("Change the rights of everything inside?", SharedWarning.Trim().Replace("the delete", "the change"), "Change rights", danger: true)) return;
        var problems = new List<string>();
        foreach (var t in targets)
        {
            var target = source.Join(folder, t.Name);
            if (!await RunAsync(pane, $"Cannot change the rights of \"{t.Name}\"", async () =>
            {
                // SFTP v3 changes what a link points at, and it may have become one since the list was read.
                await EnsureSameAsync(remote, path, folder);
                var found = await remote.FindAsync(target);
                if (found?.Kind != t.Entry.Kind) throw MacScpException.Local("It is no longer what the list shows. Refresh and look again.");
                if (inside && t.Entry.IsDirectory) problems.AddRange((await FileTree.ChangeRightsAsync(remote, target, mode)).Problems);
                else await remote.Session.ChmodAsync(target, mode);
            })) break;
        }
        ShowProblems("changed", problems);
        await pane.RefreshAsync();
    }

    private static async Task<string?> ReadLinkAsync(RemoteSource source, string path)
    {
        try { return await source.Session.ReadLinkAsync(path); }
        catch (MacScpException e) { return e.Message; }
    }

    private async Task<bool> RunAsync(PaneModel pane, string problem, Func<Task> action)
    {
        try { await action(); return true; }
        catch (MacScpException e)
        {
            _dialogs.Error(problem, e.Message);
            if (e.Kind is ErrorKind.Ssh or ErrorKind.NotConnected) pane.Report(e);
            return false;
        }
    }

    /// <summary>
    /// "Trust once" holds until the app closes. Each transfer opens its own connection, and nobody wants the same
    /// question for each. Only the very same key is remembered.
    /// </summary>
    internal sealed class RememberingPrompter(IHostKeyPrompter inner, System.Collections.Concurrent.ConcurrentDictionary<HostKeyInfo, bool> trusted) : IHostKeyPrompter
    {
        private readonly SemaphoreSlim _one = new(1, 1);

        public async Task<HostKeyDecision> DecideAsync(HostKeyInfo info, CancellationToken ct)
        {
            await _one.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (trusted.ContainsKey(info)) return HostKeyDecision.TrustOnce;
                var decision = await inner.DecideAsync(info, ct).ConfigureAwait(false);
                if (decision == HostKeyDecision.TrustOnce) trusted[info] = true;
                return decision;
            }
            finally { _one.Release(); }
        }
    }
}
