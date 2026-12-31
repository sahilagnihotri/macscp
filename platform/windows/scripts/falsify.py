"""Puts one deliberate defect at a time into a copy of the sources and reports whether the tests notice it.

Usage: python scripts/falsify.py [part of a defect name ...]
Needs the test container (scripts/test.ps1 starts it). Works in four copies under artifacts/falsify, which are kept
so the next run builds faster.
A failure only counts when it happens twice: with several builds at once, a test can also fail because the PC is slow. The real sources are never touched. Exit code 1 when a defect goes unnoticed.
"""
import os, queue, shutil, subprocess, sys, re
from concurrent.futures import ThreadPoolExecutor
here = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
repo, work = os.path.dirname(os.path.dirname(here)), os.path.join(here, 'artifacts', 'falsify')
C='src/MacSCP.Core/'
T='Sftp/SftpSession.Transfer.cs'; F='Sftp/SftpSession.Files.cs'; S='Sftp/SftpSession.cs'; K='Sftp/KnownHosts.cs'; L='Files/LocalSource.cs'; Q='Transfers/TransferQueue.cs'; R='Transfers/TransferRunner.cs'; W='Files/WindowsNames.cs'; I='Sites/SiteStore.cs'
M=[
('selection made during a refresh lost','App/Models/PaneModel.cs','select ?? [.. Selected.Select(r => r.Name)]','select ?? []','*PaneTests'),
('late folder replaces a newer one','App/Models/PaneModel.cs','if (_loading != mine) return false;','','*PaneTests'),
('command acts in the folder on screen','App/Models/MainModel.cs','source.RenameAsync(source.Join(folder, row.Name)','source.RenameAsync(source.Join(pane.Path, row.Name)','*MainTests'),
('delete without asking','App/Models/MainModel.cs','if (!_dialogs.Confirm(Ask("Delete", rows), text, "Delete", danger: true)) return;','_dialogs.Confirm(Ask("Delete", rows), text, "Delete", danger: true);','*MainTests'),
('move without asking','App/Models/MainModel.cs','if (move && !_dialogs.Confirm(','if (move && _dialogs is null && !_dialogs!.Confirm(','*MainTests'),
('same names on Windows accepted','App/Models/MainModel.cs','if (twice.Count > 0)','if (false)','*MainTests'),
('saved password sent to a typed server','App/Models/LoginModel.cs','bool same = IsSaved && site.IsSameLogin(_original);','bool same = IsSaved;','*LoginTests'),
('wrong password saved','App/Models/MainModel.cs','await session.ConnectAsync();\n                    await CloseAsync();','if (save) Profile.Sites.Update(site, secret);\n                    await session.ConnectAsync();\n                    await CloseAsync();','*MainTests'),
('host key asked for every connection','App/Models/MainModel.cs','if (_trusted.Contains(info)) return HostKeyDecision.TrustOnce;','','*MainTests'),
('recycle bin skipped','App/Shell/RecycleBin.cs','| AllowUndo |','|','*ShellTests'),
# The wildcard check of RecycleBin is not in this list on purpose: without it a test would really delete by pattern.
('changed host key treated as unknown',K,'named ? HostKeyStatus.Changed','named ? HostKeyStatus.Unknown','*'),
('unreadable known_hosts ignored',K,'throw MacScpException.Local($"Cannot read {file}','continue; throw MacScpException.Local($"Cannot read {file}','*'),
('revoked ignored',K,'if (sameKey) return HostKeyStatus.Revoked;','','*'),
('no prompter means trust',S,'Settings.Prompter is null ? HostKeyDecision.Reject','Settings.Prompter is null ? HostKeyDecision.TrustOnce','*'),
('trust once saves',S,'if (decision == HostKeyDecision.TrustAndSave)','','*'),
('operation timeout off',T,'task.WaitAsync(Settings.OperationTimeout, ct)','task.WaitAsync(ct)','*TransferTests'),
('hard link check off',"Files/NativeFile.cs",'&& info.Links == 1','','*TransferTests'),
('reparse check off',"Files/NativeFile.cs",'(uint)(FileAttributes.ReparsePoint | FileAttributes.Directory)','0','*TransferTests'),
('resume without window step back',T,'Math.Max(0, old.Size - (long)Window * ChunkSize)','old.Size','*TransferTests'),
('foreign part continued',T,'(old.Permissions & OthersMask) == 0 && ','','*TransferTests'),
# Either check alone refuses a link, because servers report links as open to everyone. So take both away.
('remote part link followed',T,'if (resume && old is { Kind: FileKind.File } && (old.Permissions & OthersMask) == 0 &&','if (resume && old is not null &&','*TransferTests'),
('existing part reused not recreated',T,'if (offset == 0 && old is not null) await RemoveFileAsync(part, ct).ConfigureAwait(false);','','*TransferTests'),
('part not private',T,'CreatePermissions = PrivateMode','CreatePermissions = DefaultMode','*TransferTests'),
('mode of replaced file lost',T,'mode = replaced is { Kind: FileKind.File } ?','mode = replaced is { Kind: FileKind.Other } ?','*TransferTests'),
('download name check off',W,'if (Problem(name) is { } problem) throw','if (name == "\\u0001" && Problem(name) is { } problem) throw','*'),
('dots in local path allowed',W,'|| Path.GetFullPath(local) != local','','*TransferTests'),
('short name reaches another file',W,'|| Path.GetFullPath(local) != local','','*QueueTests'),
('writes straight to the final name',T,'var part = PartPath(local, partId);','var part = local;','*TransferTests'),
('mtime not kept',T,'File.SetLastWriteTimeUtc(file, info.Modified.UtcDateTime);','','*TransferTests'),
('recursive delete follows links',F,'if (!(await LstatAsync(path, ct).ConfigureAwait(false)).IsDirectory)','if (!(await StatAsync(path, ct).ConfigureAwait(false)).IsDirectory)','*FileOperationTests'),
('missing file delete silent',F,'await LstatAsync(path, ct).ConfigureAwait(false);   // The library','// ','*FileOperationTests'),
('remote delete guard off','Files/PosixPath.cs','if (parts.Length < 2 ||','if (parts.Length < 1 ||','*'),
('remote guard home off','Files/PosixPath.cs','return target != homeNormalised && !','return target == "?" || !','*'),
('local delete guard off',L,'if (!IsDeletable(path, _home)) throw','if (path == "?") throw','*LocalSourceTests'),
('local guard depth',L,'if (below.Length < 2) return false;','','*PathRuleTests'),
('local rename overwrites',L,'throw MacScpException.AlreadyExists(to);\n        if (Win','{ }\n        if (Win','*LocalSourceTests'),
('no resolver overwrites',Q,'return new(ConflictAction.Skip);   //','return new(ConflictAction.Overwrite);   //','*QueueTests'),
('questions not one at a time',Q,'await queue._prompt.WaitAsync(ct).ConfigureAwait(false);','queue._prompt.Release();','*QueueTests'),
('auth errors retried',Q,'Kind: ErrorKind.ConnectionFailed or','Kind: ErrorKind.AuthenticationFailed or ErrorKind.ConnectionFailed or','*Queue*'),
('changed source resumed',R,', src.Size, src.Modified.UtcTicks','','*QueueTests'),
('part of another file resumed',R,'job.Request.Direction, from, src.Size','job.Request.Direction, src.Size','*QueueTests'),
('never resumes',R,'ct).ConfigureAwait(false) is { Kind: FileKind.File };\n','ct).ConfigureAwait(false) is { Kind: FileKind.Other };\n','*QueueTests'),
('move deletes a changed original',R,'now.Size != copied.Size || now.Modified != copied.Modified','false','*QueueTests'),
('move leaves originals',R,'await source.RemoveFileAsync(path).ConfigureAwait(false);','','*QueueTests'),
('move leaves empty folders',Q,'if (outcome is not null && entry.Job.Request.Move)','if (false)','*QueueTests'),
('move deletes through a swapped folder',R,'            if (!await IsStillInAsync(source, path, folder).ConfigureAwait(false)) return','            if (false) return','*QueueTests'),
('reads through a swapped folder',R,'        if (!await IsStillInAsync(source, path, folder).ConfigureAwait(false)) throw Replaced(path);','','*QueueTests'),
('answer for all outlives its transfer',Q,'answers.TryGetValue(entry.Job.Batch','answers.TryGetValue(Guid.Empty','*QueueTests'),
('password kept for another server','Sites/Site.cs','Host == other.Host && ','','*SiteTests'),
('cursor lost on refresh','App/Views/PaneView.xaml.cs','keepCursor && _cursor.Path','false && _cursor.Path','*WindowTests'),
('way up can be marked','App/Views/PaneView.xaml.cs','if (!row.IsParent) { if (List','if (true) { if (List','*WindowTests'),
('select all takes the way up','App/Views/PaneView.xaml.cs','List.SelectedItems.Remove(up);','_ = up;','*WindowTests'),
('keys taken from a text box','App/Views/MainWindow.xaml.cs','&& !(everywhere && Keyboard.FocusedElement is not TextBox)','&& false','*WindowTests'),
('buttons not updated','App/Views/MainWindow.xaml.cs','b.IsEnabled = c.Can();','','*WindowTests'),
('buttons not updated on a selection','App/Views/MainWindow.xaml.cs','CommandManager.RequerySuggested += _update = UpdateButtons;','_update = UpdateButtons;','*WindowTests'),
('folder not remembered','App/Views/MainWindow.xaml.cs',', LocalFolder = _model.Local.Path','','*WindowTests'),
('drop target not shown','App/Themes/Styles.xaml','Property="v:PaneView.IsDropTarget" Value="True"','Property="v:PaneView.IsDropTarget" Value="False"','*WindowTests'),
('list not read from the real folder','App/Models/PaneModel.cs','source is RemoteSource ? await source.RealFolderAsync(path, mine.Token) : path','path','*MainTests'),
('typed path stays after Esc','App/Views/PaneView.xaml.cs','PathBox.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget()','_ = PathBox.Text','*WindowTests'),
('drop ignores the folder under the mouse','App/Views/PaneView.xaml.cs','_main.Transfer(from, from.Selected, folder)','_main.Transfer(from, from.Selected)','*ServerWindowTests'),
('pane takes its own files','App/Views/PaneView.xaml.cs','&& from == _main.Other(_pane)','','*ServerWindowTests'),
('second server replaces the first','App/Views/MainWindow.xaml.cs','if (_model.IsConnected)\n','if (false)\n','*ServerWindowTests'),
('changes in a swapped folder','App/Models/MainModel.cs','if (source is RemoteSource && await source.RealFolderAsync(path) != folder)','if (false)','*MainTests'),
('rename in a swapped folder','App/Models/MainModel.cs','await EnsureSameAsync(source, path, folder); await source.RenameAsync','await source.RenameAsync','*MainTests'),
('new folder in a swapped folder','App/Models/MainModel.cs','await EnsureSameAsync(source, path, folder); await source.MakeDirectoryAsync','await source.MakeDirectoryAsync','*MainTests'),
('move from a swapped folder','App/Models/MainModel.cs','move || from.Side == Side.Local ? listed : null','null','*MainTests'),
('rights of a swapped link changed','App/Models/MainModel.cs','found?.Kind != t.Entry.Kind','false','*MainTests'),
('picked file not guarded',R,'if (around is null && NeedsRealFolder(job)) hooks','if (false) hooks','*QueueTests'),
('opened file not checked','Sftp/SftpSession.Transfer.cs','if (folder is not null && !NativeFile.IsIn(input, local, folder)) throw','if (false) throw','*TransferTests'),
('plain upload of a picked file not guarded',R,'(around is null && NeedsRealFolder(job))','(around is null && job.Request.Move)','*QueueTests'),
('source not checked again after the question',R,'            src = await FindSourceFileAsync(source, from, around, ct).ConfigureAwait(false);','','*QueueTests'),
('folder of the first attempt forgotten',Q,'j => j with { SourceFolder = folder }','j => j','*QueueTests'),
('names that differ in case collide',R,'taken.Add(child.Name) ?','taken.Add(child.Name) || true ?','*QueueTests'),
('hidden names not counted','Files/RemoteSource.cs','all.Count - safe.Count','0','*QueueTests'),
('links in folders transferred',R,'FileKind.Symlink => "link, not followed",','','*QueueTests'),
('damaged site file overwritten',I,'File.Move(path, aside, overwrite: false);','','*SiteTests'),
('empty site in the file',I,'sites.Contains(null!)','false','*SiteTests'),
('key given twice in the file',I,' or ArgumentException)',')','*SiteTests'),
('large version taken for damage',I,'v.TryGetValue(out long n)','v.TryGetValue(out long n) && n < int.MaxValue','*SiteTests'),
('newer site file overwritten',I,'if (version > FormatVersion)','if (version > 99)','*SiteTests'),
('secret kept after removal',I,'secrets.Remove(gone.SecretAccount);','','*SiteTests'),
('password reused as passphrase',I,'if (!sites[i].IsSameLogin(site)) secrets.Remove(site.SecretAccount);','','*SiteTests'),
('site changed although its secret was not saved',I,'            Save(new List<Site>(sites) { [i] = site });\n            try { StoreSecret(site, site.Auth == SiteAuth.Agent ? "" : secret); }\n            catch { Save(sites); throw; }','            Save(new List<Site>(sites) { [i] = site });\n            StoreSecret(site, site.Auth == SiteAuth.Agent ? "" : secret);','*SiteTests'),
('two jobs write one file',Q,'if (IsClaimed(DestinationOf(e.Job), e)) continue;','','*QueueTests'),
('claims compare case',Q,'destination, StringComparison.OrdinalIgnoreCase)','destination, StringComparison.Ordinal)','*QueueTests'),
('keep both ignores claims',R,' || !hooks.TryClaim(target.Join(folder, n))','','*QueueTests'),
('download replaces a file that was there',T,'|| !overwrite && File.Exists(local)) throw','|| false) throw','*TransferTests'),
('download replaces a file that appeared',T,'File.Move(part, local, overwrite);','File.Move(part, local, true);','*TransferTests'),
('upload replaces a file that was there',T,'existing.IsDirectory || !overwrite','existing.IsDirectory','*TransferTests'),
('upload replaces a file that appeared',T,'            if (!overwrite) throw MacScpException.AlreadyExists(remote);\n            ct.Throw','            ct.Throw','*TransferTests'),
('password in ToString','Sftp/ConnectionSettings.cs',' { public override string ToString() => "Password"; }',';','*ConnectionTests'),
# From the review of the finished app.
('review: dot name acts on another file',L,"n[^1] is '.' or ' '",'false','*LocalSourceTests'),
('review: cancel between remove and rename',T,'            ct = CancellationToken.None;\n','','*TransferTests'),
('review: refused rights lose the upload',T,'catch (MacScpException e) when (e.Kind is ErrorKind.PermissionDenied or ErrorKind.Sftp) { return false; }','catch (MacScpException e) when (e.Kind is ErrorKind.Local) { return false; }','*TransferTests'),
('review: impossible date sent',T,'modified.ToUnixTimeSeconds() is < 0 or > uint.MaxValue || ','','*TransferTests'),
('review: read only target noticed late',T,'if (replaced != 0) CheckReplaceable(local, replaced);','','*TransferTests'),
('review: target in use noticed late',T,'if (NativeFile.WhyNotReplaceable(local) is { } reason)','if (NativeFile.WhyNotReplaceable(local) is { Length: 0 } reason)','*TransferTests'),
('review: hidden lost',T,'(replaced & FileAttributes.Hidden) != 0','false','*TransferTests'),
('review: long part name',S,'> 255) break;','> 9999) break;','*TransferTests'),
('review: left out names not told',R,'hidden == 0 ? null','hidden >= 0 ? null','*QueueTests'),
('review: progress does not count',Q,'(entry.Furthest, entry.Failures) = (done, 0)','entry.Furthest = done','*QueueTests'),
('review: outage fails everything',Q,'if (noConnection)\n','if (false)\n','*QueueTests'),
('review: next job knocks at once',Q,'if (noConnection && _connected == 0) _offlineUntil','if (false) _offlineUntil','*QueueTests'),
('review: second session refused stops all',Q,'else if (noConnection && (_connected > 0','else if (false && (_connected > 0','*QueueTests'),
('review: overwrite asked twice',Q,'if (decision.Action == ConflictAction.Overwrite) entry.Replace = new(info.DestinationSize, info.DestinationModified);','','*QueueTests'),
('review: overwrite holds for a changed file',Q,'entry.Replace == new FileStamp(info.DestinationSize, info.DestinationModified)','entry.Replace is not null','*QueueTests'),
('review: cancel for all asks again',Q,'if (decision.Action == ConflictAction.Cancel)\n','if (false)\n','*QueueTests'),
('review: cancel for all kept on retry',Q,'== ConflictAction.Cancel) _answers.Remove','== ConflictAction.Skip) _answers.Remove','*QueueTests'),
('review: site list not reread',I,'        _newer = null;\n        string text;','        _newer = null;\n        if (_seen is not null) return _seen;\n        return _seen = Read();\n    }\n    private List<Site>? _seen;\n    private List<Site> Read()\n    {\n        string text;','*SiteTests'),
('review: site list not locked',I,'try { mine = _mutex.WaitOne(TimeSpan.FromSeconds(10)); }','try { _mutex.Dispose(); _mutex = new(false); mine = _mutex.WaitOne(); }','*SiteTests'),
('edit: half a save sent',"Editing/EditFolder.cs",'if (!still || _sending','if (_sending','*EditFolderTests'),
('edit: replaces anything on the server',"Editing/EditFolder.cs",'Replaces: Server)','Replaces: null)','*EditFolderTests'),
('edit: unsent copy deleted',"Editing/EditFolder.cs",'if (file.IsSending || file.HasUnsent && File.Exists(file.LocalPath)) return false;','','*EditFolderTests'),
('edit: failed upload hammered',"Editing/EditFolder.cs",'|| now == _failed) &&',') &&','*EditFolderTests'),
('edit: copy of another folder deleted',"Editing/EditFolder.cs",'Path.GetDirectoryName(file.Folder) != Path.TrimEndingDirectorySeparator(root) ||','','*EditFolderTests'),
('edit: started by the shell',"Editing/Editors.cs",'UseShellExecute = false','UseShellExecute = true','*EditorTests'),
('edit: batch file as editor',"Editing/Editors.cs",'|| !program.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)','','*EditorTests'),
('edit: node mode kept',"Editing/Editors.cs",'info.Environment.Remove("ELECTRON_RUN_AS_NODE");','','*EditorTests'),
('sync: unreadable folder is empty',"Sync/FolderSync.cs",'result.Add(new(at.Path, SyncAction.Nothing, "cannot be compared: " + e.Message, false, dir, dir, at.Local, at.Remote));','','*SyncTests'),
('sync: links followed',"Sync/FolderSync.cs",'if ((a ?? b)!.Kind is FileKind.Symlink or FileKind.Other || b?.Kind is FileKind.Symlink or FileKind.Other)','if (false)','*SyncTests'),
('sync: both ways deletes',"Sync/FolderSync.cs",'if (options.Direction != SyncDirection.ToThisPc) Add(SyncAction.Upload','if (options.Direction == SyncDirection.ToServer) Add(SyncAction.Upload','*SyncTests'),
('sync: older replaces newer by itself',"Sync/FolderSync.cs",'Add(SyncAction.Upload, reason, newer > 0)','Add(SyncAction.Upload, reason, true)','*SyncTests'),
('sync: changed target replaced',"Transfers/TransferQueue.cs",'entry.Replace == new FileStamp(info.DestinationSize, info.DestinationModified)','entry.Replace is not null','*SyncTests'),
('sync: changed file deleted',"Sync/FolderSync.cs",'if (now.Kind != seen.Kind || now.Kind == FileKind.File && FileStamp.Of(now) != FileStamp.Of(seen))','if (false)','*SyncTests'),
('sync: deletes what both sides have',"Sync/FolderSync.cs",'if (await (here ? remote : local).FindAsync(other, ct).ConfigureAwait(false) is not null)','if (false)','*SyncTests'),
('sync: deletes behind a link',"Sync/FolderSync.cs",'if (await source.RealFolderAsync(folder, ct).ConfigureAwait(false) != (here ? item.LocalFolder : item.RemoteFolder))','if (false)','*SyncTests'),
('sync: link swapped in here',"Sync/FolderSync.cs",'await local.RealFolderAsync(Plain(here), ct).ConfigureAwait(false) != here ||','','*SyncTests'),
('sync: link swapped in there',"Sync/FolderSync.cs",'|| await remote.RealFolderAsync(there, ct).ConfigureAwait(false) != there','','*SyncTests'),
('edit: copy not marked',"Editing/EditFolder.cs",'{ MarkAsForeign(); ','{ ','*EditFolderTests'),
('sync: names in two cases mixed up',"Sync/FolderSync.cs",'if (h.Count > 1 || t.Count > 1) {','if (false) {','*SyncTests'),
]
slots = queue.Queue()
def prepare(n):
    slot = os.path.join(work, f'slot{n}')
    for part in ('platform/windows', 'shared'):
        for folder, names, files in os.walk(os.path.join(repo, part)):
            names[:] = [x for x in names if x not in ('bin', 'obj', 'artifacts')]
            to = os.path.join(slot, os.path.relpath(folder, repo)); os.makedirs(to, exist_ok=True)
            for x in files: copy(os.path.join(folder, x), os.path.join(to, x))
    slots.put(slot)
def copy(a, b):
    data = open(a, 'rb').read()
    if not os.path.exists(b) or open(b, 'rb').read() != data: open(b, 'wb').write(data)
def failures(tests):
    r = subprocess.run(tests, capture_output=True, text=True, encoding='utf-8', errors='replace')
    return set(re.findall(r'^failed MacSCP\.(?:Core|App)\.Tests\.(\S+?)(?:\(| \()', r.stdout, re.M)), r.returncode
def run(m):
    name, file, old, new, flt = m
    slot = slots.get()
    try:
        root = os.path.join(slot, 'platform', 'windows'); app = file.startswith('App/'); suite = 'MacSCP.App.Tests' if app else 'MacSCP.Core.Tests'
        p = os.path.join(root, 'src/MacSCP.App/' + file[4:] if app else C + file)
        original = open(p, 'rb').read(); s = original.decode('utf-8').replace('\r\n', '\n')
        if s.count(old) != 1: return f'BAD MUTATION  {name}: {s.count(old)} matches'
        try:
            open(p, 'w', encoding='utf-8').write(s.replace(old, new))
            t = os.path.join(root, 'tests', suite)
            b = subprocess.run(['dotnet', 'build', t, '-v', 'quiet', '-nologo', '-p:TreatWarningsAsErrors=false', '--disable-build-servers'], capture_output=True, text=True)
            if b.returncode: return f'DOES NOT BUILD {name}: ' + ' '.join(re.findall(r'error [^\[]*', b.stdout)[:1])
            tests = [os.path.join(t, 'bin', 'Debug', 'net11.0-windows', *(['win-x64'] if app else []), suite + '.exe'), '--timeout', '90s', '--progress', 'off', '--parallel', 'all', '--filter-class', flt]
            failed, code = failures(tests)
            if failed: failed &= failures(tests)[0]
        finally: open(p, 'wb').write(original)
        return f'noticed   {name}: {len(failed)} ({", ".join(sorted(failed)[:3])})' if failed else f'NOT NOTICED {name} (exit {code})'
    finally: slots.put(slot)
only = sys.argv[1:]
todo = [m for m in M if not only or any(o in m[0] for o in only)]
bad = 0
with ThreadPoolExecutor(4) as ex:
    list(ex.map(prepare, range(4)))
    for line in ex.map(run, todo):
        bad += not line.startswith('noticed'); print(line, flush=True)
print(f'{len(todo) - bad} of {len(todo)} defects noticed')
sys.exit(bad > 0)
