"""Puts one deliberate defect at a time into a copy of the sources and reports whether the tests notice it.

Usage: python scripts/falsify.py [part of a defect name ...]
       python scripts/falsify.py --check   only looks whether each defect still matches exactly one place, in a second
Needs the test container (scripts/test.ps1 starts it). Works in five copies under artifacts/falsify, which are kept
so the next run builds faster. At the end the tests that noticed something run once more without a defect: when one fails then too,
the PC or the test server is at fault and the run proves nothing. Which test noticed a defect is remembered there too, and that test is asked first the next time.
A failure only counts when it happens twice: with several builds at once, a test can also fail because the PC is slow. The real sources are never touched. Exit code 1 when a defect goes unnoticed.
Never add a defect that can reach anything outside the folders of its test: the broken code really runs.
"""
import json, msvcrt, os, queue, re, shutil, subprocess, sys, threading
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
('wrong password saved','App/Models/MainModel.cs','session = await opener.OpenAsync(mine.Token);\n                    await CloseAsync();','if (save) Profile.Sites.Update(site, secret);\n                    session = await opener.OpenAsync(mine.Token);\n                    await CloseAsync();','*MainTests'),
('host key asked for every connection','App/Models/MainModel.cs','if (trusted.ContainsKey(info)) return HostKeyDecision.TrustOnce;','','*MainTests'),
('recycle bin skipped','App/Shell/RecycleBin.cs','| AllowUndo |','|','*ShellTests'),
# The wildcard check of RecycleBin is not in this list on purpose: without it a test would really delete by pattern.
('changed host key treated as unknown',K,'named ? HostKeyStatus.Changed','named ? HostKeyStatus.Unknown','*'),
('unreadable known_hosts ignored',K,'throw MacScpException.Local($"Cannot read {file}','continue; throw MacScpException.Local($"Cannot read {file}','*'),
('revoked ignored',K,'if (sameKey) return HostKeyStatus.Revoked;','','*'),
('no prompter means trust',S,'Settings.Prompter is null ? HostKeyDecision.Reject','Settings.Prompter is null ? HostKeyDecision.TrustOnce','*ConnectionTests'),
('trust once saves',S,'if (decision == HostKeyDecision.TrustAndSave)','','*ConnectionTests'),
('operation timeout off',T,'task.WaitAsync(Settings.OperationTimeout, ct)','task.WaitAsync(ct)','*TransferTests'),
('hard link check off',"Files/NativeFile.cs",' && info.Links == 1) return handle;',') return handle;','*TransferTests'),
('reparse check off',"Files/NativeFile.cs",'const uint unwanted = (uint)(FileAttributes.ReparsePoint | FileAttributes.Directory)','const uint unwanted = 0','*TransferTests'),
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
('local delete guard off',L,'if (IsDeletable(path, _home)) attributes','if (path != "?") attributes','*LocalSourceTests'),
('local guard depth',L,'if (top ? below.Length != 1 || root.Length != 3 : below.Length < 2) return false;','','*PathRuleTests'),
('local rename overwrites',L,'throw MacScpException.AlreadyExists(to);\n        if (Win','{ }\n        if (Win','*LocalSourceTests'),
('no resolver overwrites',Q,'return new(ConflictAction.Skip);   //','return new(ConflictAction.Overwrite);   //','*QueueTests'),
('questions not one at a time',Q,'await queue._prompt.WaitAsync(ct).ConfigureAwait(false);','queue._prompt.Release();','*QueueTests'),
('auth errors retried',Q,'Kind: ErrorKind.ConnectionFailed or','Kind: ErrorKind.AuthenticationFailed or ErrorKind.ConnectionFailed or','*Queue*'),
('changed source resumed',R,', src.Size, src.Modified.UtcTicks','','*QueueTests'),
('never resumes',R,'ct).ConfigureAwait(false) is { Kind: FileKind.File };\n','ct).ConfigureAwait(false) is { Kind: FileKind.Other };\n','*QueueTests'),
('move deletes a changed original',R,'now.Size != copied.Size || now.Modified != copied.Modified','false','*QueueTests'),
('move leaves originals',R,'await source.RemoveFileAsync(path).ConfigureAwait(false);','','*QueueTests'),
('move leaves empty folders',Q,'if (outcome is not null && entry.Job.Request.Move)','if (false)','*QueueTests'),
('move deletes through a swapped folder',R,'            if (!await IsStillInAsync(source, path, folder).ConfigureAwait(false)) return','            if (false) return','*QueueTests'),
('reads through a swapped folder',R,'        if (!await IsStillInAsync(source, path, folder).ConfigureAwait(false)) throw Replaced(path);','','*QueueTests'),
('answer for all outlives its transfer',Q,'if (queue._answers.TryGetValue((entry.Job.Batch,','if (queue._answers.TryGetValue((Guid.Empty,','*QueueTests'),
('password kept for another server','Sites/Site.cs','Host == other.Host && ','','*SiteTests'),
('cursor lost on refresh','App/Views/PaneView.xaml.cs','keepCursor && _cursor.Path','false && _cursor.Path','*WindowTests'),
('way up can be marked','App/Views/PaneView.xaml.cs','if (!row.IsParent) { if (List','if (true) { if (List','*WindowTests'),
('select all takes the way up','App/Views/PaneView.xaml.cs','List.SelectedItems.Remove(up);','_ = up;','*WindowTests'),
('keys taken from a text box','App/Views/SessionView.xaml.cs','&& !(everywhere && Keyboard.FocusedElement is not TextBox)','&& false','*WindowTests'),
('buttons not updated','App/Views/SessionView.xaml.cs','b.IsEnabled = c.Can();','','*WindowTests'),
('buttons not updated on a selection','App/Views/SessionView.xaml.cs','CommandManager.RequerySuggested += _update = UpdateButtons;','_update = UpdateButtons;','*WindowTests'),
('Windows ends a running transfer','App/App.Ending.cs','        e.Cancel = true;','','*EndingTests'),
('Windows ends the app: asks twice','App/App.Ending.cs','if (window.OwnedWindows.Cast<Window>().Any(w => w.IsVisible)) return;','','*EndingTests'),
('Windows ends the app: always refused','App/Models/MainModel.Ending.cs','s.Transfers.IsUnfinished || s.Edits.Rows.Count > 0','true','*EndingTests'),
('Windows ends the app: open files forgotten','App/Models/MainModel.Ending.cs',' || s.Edits.Rows.Count > 0','','*EndingTests'),
('folder not remembered','App/Views/MainWindow.xaml.cs',', LocalFolder = shown.Local.Path','','*WindowTests'),
('drop target not shown','App/Themes/Styles.xaml','Property="v:PaneView.IsDropTarget" Value="True"','Property="v:PaneView.IsDropTarget" Value="False"','*WindowTests'),
('list not read from the real folder','App/Models/PaneModel.cs','source is RemoteSource ? await source.RealFolderAsync(path, mine.Token) : path','path','*MainTests'),
('typed path stays after Esc','App/Views/PaneView.xaml.cs','PathBox.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget()','_ = PathBox.Text','*WindowTests'),
('drop ignores the folder under the mouse','App/Views/PaneView.xaml.cs','_main.Transfer(from, from.Selected, folder)','_main.Transfer(from, from.Selected)','*ServerWindowTests'),
('pane takes its own files','App/Views/PaneView.xaml.cs','&& from == _main.Other(_pane)','','*ServerWindowTests'),
('second server replaces the first','App/Views/MainWindow.xaml.cs','if (!from.Model.IsConnected && !from.Model.IsConnecting)','if (true)','*ServerWindowTests'),
('changes in a swapped folder','App/Models/MainModel.cs','if (source is RemoteSource && await source.RealFolderAsync(path) != folder)','if (false)','*MainTests'),
('rename in a swapped folder','App/Models/MainModel.cs','await EnsureSameAsync(source, path, folder); await source.RenameAsync','await source.RenameAsync','*MainTests'),
('new folder in a swapped folder','App/Models/MainModel.cs','await EnsureSameAsync(source, path, folder); await source.MakeDirectoryAsync','await source.MakeDirectoryAsync','*MainTests'),
('move from a swapped folder','App/Models/MainModel.cs','}), listed, move || from.Side == Side.Local);','}), null, false);','*MainTests'),
('rights of a swapped link changed','App/Models/MainModel.cs','found?.Kind != t.Entry.Kind','false','*MainTests'),
('picked file not guarded',R,'if (around is null && NeedsRealFolder(job)) hooks','if (false) hooks','*QueueTests'),
('opened file not checked','Sftp/SftpSession.Transfer.cs','if (folder is not null && !NativeFile.IsIn(input, local, folder)) throw','if (false) throw','*TransferTests'),
('plain upload of a picked file not guarded',R,'(around is null && NeedsRealFolder(job))','(around is null && job.Request.Move)','*QueueTests'),
('source not checked again after the question',R,'            src = await FindSourceFileAsync(source, from, around, ct).ConfigureAwait(false);','','*QueueTests'),
('folder of the first attempt forgotten',Q,'j => j with { SourceFolder = folder }','j => j','*QueueTests'),
('names that differ in case collide',R,'taken.Add(child.Name) ?','taken.Add(child.Name) || true ?','*QueueTests'),
('hidden attribute not seen',L," || item.Attributes.HasFlag(FileAttributes.Hidden)",'','*LocalSourceTests'),
('hidden attribute not used','App/Models/PaneModel.cs','ShowHidden || !e.IsHidden',"ShowHidden || !e.Name.StartsWith('.')",'*PaneTests'),
('port after brackets lost','App/Models/LoginModel.cs','Port = host[(end + 2)..];','','*LoginTests'),
('jump host not told','Sites/SshConfigImporter.cs','if (jumps.Count > 0)','if (jumps.Count > 99)','*SshConfigTests'),
('jump host none is told','Sites/SshConfigImporter.cs','!way.Equals("none", StringComparison.OrdinalIgnoreCase)','true','*SshConfigTests'),
('drop on the PC side refused','App/Views/PaneView.xaml.cs','from != _pane && e.Data','from != _pane && _pane.Side == Side.Remote && e.Data','*ServerWindowTests'),
('PC side copies its own files','App/Views/PaneView.xaml.cs','from != _pane && e.Data','e.Data','*ServerWindowTests'),
('cancel does not stop connecting','App/Models/MainModel.Connecting.cs','        attempt.Cancel();\n','','*CancelConnectingTests'),
('cancel keeps what is logged in','App/Models/MainModel.Connecting.cs','if (!entered) return;','if (!entered || again || !again) return;','*CancelConnectingTests'),
('cancel of a reconnect ends the queue','App/Models/MainModel.Connecting.cs','if (!again) {','if (!again || entered) {','*CancelConnectingTests'),
('folder lost by a stopped reconnect','App/Models/MainModel.cs','Remote.Path.Length > 0 ? Remote.Path : _folder','Remote.Path','*CancelConnectingTests'),
('Esc does not stop connecting','App/Views/SessionView.xaml.cs','if (key == Key.Escape && !_model.IsConnecting) return false;','if (key == Key.Escape) return false;','*CancelConnectingTests'),
('no cancel over the old list','App/Views/PaneView.xaml.cs','Connecting.Visibility = connecting ?','Connecting.Visibility = connecting && !_pane.HasSource ?','*CancelConnectingTests'),
('reconnect offered while connecting','App/Views/PaneView.xaml.cs','_main.IsLost && !connecting;','_main.IsLost;','*CancelConnectingTests'),
('login: password sent as the code','Sftp/LoginConversation.cs','answers.Length).Where(n => answers[n] is null)','answers.Length).Where(n => answers[n] is null && (answers[n] = password) is null)','*OneTimeCodeTests'),
('login: password given again and again','Sftp/LoginConversation.cs','(password, true);\n','(password, false);\n','*OneTimeCodeTests'),
('login: refused key leads to a question','Sftp/LoginConversation.cs','if (password is null && !Partial) return null;','','*OneTimeCodeTests'),
('login: accepted step not seen','Sftp/LoginConversation.cs','id.Name == "PartialSuccessAuth"','id.Name == ""','*OneTimeCodeTests'),
('login: refused password asked in the wrong place','Sftp/LoginConversation.cs','|| attempt > 1 && !Asked) return null;','|| attempt > 99) return null;','*OneTimeCodeTests'),
('login: asks for ever','Sftp/LoginConversation.cs','if (++_questions > MaxQuestions) return null;','','*OneTimeCodeTests'),
('login: no does not end it','Sftp/LoginConversation.cs','Cancelled = true; throw new OperationCanceledException();','return null;','*OneTimeCodeTests'),
('login: hurries the user',S,'waiting ? Timeout.InfiniteTimeSpan :','waiting ? Settings.ConnectTimeout :','*OneTimeCodeTests'),
('login: hurries the phone',S,'Settings.ConnectTimeout > AfterAnAnswer ? Settings.ConnectTimeout : AfterAnAnswer','Settings.ConnectTimeout','*OneTimeCodeTests'),
('login: hidden characters shown','Sftp/LoginQuestion.cs','case UnicodeCategory.Format or','case','*OneTimeCodeTests'),
('login: endless text shown','Sftp/LoginQuestion.cs','if (clean.Length >= longest)','if (clean.Length < 0)','*OneTimeCodeTests'),
('login: words before the question lost','Sftp/LoginConversation.cs',', .. parts.Select(p => p.Item1)]',']','*OneTimeCodeTests'),
('login: each session asks again','Sftp/SessionOpener.cs','.Where(l => l.TryShare())','.Where(l => l.GetHashCode() == 0)','*OneTimeCodeTests'),
('login: both workers ask after a no','Sftp/SessionOpener.cs','if (_refusals != before)','if (_refusals < before)','*OneTimeCodeTests'),
('login: connection stays open',S,'if (--_users > 0) return;','if (--_users > -9) return;','*OneTimeCodeTests'),
('login: missing answer not explained',S,'when talk.Unanswered','when talk.Cancelled','*OneTimeCodeTests'),
('login: the queue logs in by itself','App/Models/MainModel.cs','new TransferQueue(_opener.OpenAsync,','new TransferQueue(ct => new SessionOpener(_settings!).OpenAsync(ct),','*LoginQuestionTests'),
('login: no is shown as an error','App/Models/MainModel.cs','LoginCancelled) { return false; }\n                // After','LoginCancelled && _opener is not null) { return false; }\n                // After','*LoginQuestionTests'),
('login: no to a reconnect is shown as an error','App/Models/MainModel.cs','        catch (MacScpException e) when (e.Kind == ErrorKind.LoginCancelled) { return false; }\n        catch','        catch','*LoginQuestionTests'),
('login: password asked after wrong codes','App/Models/MainModel.cs',' && opener?.AsksUser != true','','*LoginQuestionTests'),
('login: connection outlives the tab','App/Models/MainModel.cs','        if (opener is not null) await opener.DisposeAsync();\n        if (!IsQuitting)','        if (!IsQuitting)','*LoginQuestionTests'),
('login: what is typed can be read','App/Views/Dialogs.Login.cs','prompt.IsSecret ? new PasswordBox()','prompt.IsSecret && prompt.Text.Length == 0 ? new PasswordBox()','*LoginQuestionTests'),
('login: refusal not told','App/Views/Dialogs.Login.cs','question.IsRefused ? "It','question.IsRefused && question.Title == "?" ? "It','*LoginQuestionTests'),
('login: corrected password saved as it was typed first','App/Models/MainModel.cs','site.Auth == SiteAuth.Password && session.AskedPassword','site.Auth == SiteAuth.Agent','*LoginQuestionTests'),
('login: question for the password not noted','Sftp/LoginConversation.cs','AskedPassword |= prompts.Any(IsPassword);','','*OneTimeCodeTests'),
('login: one session for each login not understood',S,'if (alive && e is SshChannelException) return null;','','*OneTimeCodeTests'),
('login: a third login for the same server','Sftp/SessionOpener.cs','else wait = true;','','*OneTimeCodeTests'),
('login: a further login looks like a lost one','Sftp/SessionOpener.cs','IsFurther = further }','IsFurther = false }','*OneTimeCodeTests'),
('login: the further login is not kept','Sftp/SessionOpener.cs','link.TryShare()) _kept.Add(link);','link.TryShare()) { if (_kept.Count == 0) _kept.Add(link); else link.Release(); }','*OneTimeCodeTests'),
('login: reason for the further login not told','App/Views/Dialogs.Login.cs','question.IsFurther ?','question.IsFurther && question.Title == "?" ?','*LoginQuestionTests'),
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
('upload replaces a file that appeared',T,'            if (!overwrite) throw MacScpException.AlreadyExists(remote);\n            if (ensureSame','            if (ensureSame','*TransferTests'),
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
('review: second session refused stops all',Q,'noConnection && others && _working > 1','false && _working > 1','*QueueTests'),
('review: overwrite asked twice',Q,'if (decision.Action == ConflictAction.Overwrite) (entry.Replace, entry.ReplaceLink) = (new(info.DestinationSize, info.DestinationModified), info.DestinationIsLink);','','*QueueTests'),
('review: overwrite holds for a changed file',Q,'entry.Replace == new FileStamp(info.DestinationSize, info.DestinationModified)','entry.Replace is not null','*QueueTests'),
('review: cancel for all asks again',Q,'if (decision.Action == ConflictAction.Cancel)\n','if (false)\n','*QueueTests'),
('review: cancel for all kept on retry',Q,'== ConflictAction.Cancel) _answers.Remove','== ConflictAction.Skip) _answers.Remove','*QueueTests'),
('review: site list not reread',I,'        _newer = null;\n        string text;','        _newer = null;\n        if (_seen is not null) return _seen;\n        return _seen = Read();\n    }\n    private List<Site>? _seen;\n    private List<Site> Read()\n    {\n        string text;','*SiteTests'),
('review: site list not locked',I,'try { mine = _mutex.WaitOne(TimeSpan.FromSeconds(10)); }','try { _mutex.Dispose(); _mutex = new(false); mine = _mutex.WaitOne(); }','*SiteTests'),
('edit: half a save sent',"Editing/EditFolder.cs",'if (!still || _sending','if (_sending','*EditFolderTests'),
('edit: replaces anything on the server',"Editing/EditFolder.cs",'Replaces: Server,','Replaces: null,','*EditFolderTests'),
('edit: unsent copy deleted',"Editing/EditFolder.cs",'if (file.IsSending || file.HasUnsent && File.Exists(file.LocalPath)) return false;','','*EditFolderTests'),
('edit: failed upload hammered',"Editing/EditFolder.cs",'|| now == _failed) &&',') &&','*EditFolderTests'),
('edit: copy of another folder deleted',"Editing/EditFolder.cs",'Path.GetDirectoryName(file.Folder) != Path.TrimEndingDirectorySeparator(root) ||','','*EditFolderTests'),
('leftover: changed copy deleted', 'Editing/Leftovers.cs', 'if (Convert.ToHexStringLower(SHA256.HashData(file)) != hash) return false;', '', '*LeftoverTests'),
('leftover: deleted while an editor writes', 'Editing/Leftovers.cs', 'shareRead = 1,', 'shareRead = 7,', '*LeftoverTests'),
('leftover: file beside the copy ignored', 'Editing/Leftovers.cs', 'entries is [FileInfo copy]', 'entries is [FileInfo copy, ..]', '*LeftoverTests'),
('leftover: damaged record trusted', 'Editing/Leftovers.cs', 'return good ? r : null;', 'return r;', '*LeftoverTests'),
('leftover: link followed', 'Editing/Leftovers.cs', 'if (folder.Attributes.HasFlag(FileAttributes.ReparsePoint)) return null;   // Not made by this app.', '', '*LeftoverTests'),
('leftover: root behind a link', 'Editing/Leftovers.cs', 'if (!all.Exists || all.Attributes.HasFlag(FileAttributes.ReparsePoint)) return result;', 'if (!all.Exists) return result;', '*LeftoverTests'),
('leftover: links in it not seen', 'Editing/Leftovers.cs', 'IsLink(e) || e is', 'e is', '*LeftoverTests'),
('leftover: asked again after keep', 'Editing/Leftovers.cs', 'if (server is null || record.KeptAfterLogin', 'if (record.KeptAfterLogin', '*LeftoverTests'),
('leftover: copy of a running app taken', 'Editing/Leftovers.cs', 'FileAccess.Write, FileShare.Delete, 1', 'FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 1', '*LeftoverTests'),
('leftover: unfinished download kept', 'Editing/Leftovers.cs', 'if (record is { Arrived: false } && entries', 'if (false && entries', '*LeftoverTests'),
('leftover: record says sent while sending', 'Editing/EditFolder.cs', 'Remember();   // From now on nobody knows what the server has.', '', '*LeftoverTests'),
('leftover: record not renewed by a save', 'Editing/EditFolder.cs', '        (_sending, _again) = (null, false);\n        Remember();\n','        (_sending, _again) = (null, false);\n', '*LeftoverTests'),
('leftover: later save counted as sent', 'Editing/EditFolder.cs', 'if (Now() != Sent) hash = null;', '', '*LeftoverTests'),
('leftover: given up copy stays locked', 'Editing/EditFolder.cs', 'finally { file.Note.Dispose(); }', 'finally { }', '*LeftoverTests'),
('leftover: deleted without a question', 'App/Models/LeftoversModel.cs', 'if (!dialogs.Confirm(', 'if (dialogs.Confirm(', '*LeftoverTests'),
('leftover: delete with links', 'App/Models/LeftoversModel.cs', 'if (row.Copy.HoldsLinks)', 'if (false)', '*LeftoverTests'),
('leftover: question not shown counts as answered', 'App/Models/MainModel.Leftovers.cs', '&& _dialogs.Leftovers(model)) model', '&& (_dialogs.Leftovers(model) || true)) model', '*LeftoverTests'),
('leftover: Escape does nothing', 'App/Views/Dialogs.Leftovers.cs', 'isDefault: true, isCancel: true', 'isDefault: true', '*LeftoverTests'),
('leftover: start does not ask', 'App/Views/MainWindow.xaml.cs', 'await first.Model.AskAboutLeftoversAsync();', '', '*LeftoverEndToEndTests'),
('leftover: record without the server', 'App/Models/EditsModel.cs', ', new(source.Session.Settings.Host, source.Session.Settings.Port, source.Session.Settings.Username))', ')', '*LeftoverEndToEndTests'),
('send again: lost behind a failed try','App/Models/EditsModel.cs','                row.File.SendAgain();\n                break;','                break;','*SendAgainTests'),
 ('send again: lost when the running try fails','App/Models/EditsModel.cs','state.IsActive(): row.File.SendAgain(); break;','state.IsActive(): break;','*SendAgainTests'),
 ('send again: lost when the queue puts it aside','App/Models/EditsModel.cs','if (again) {','if (false) {','*SendAgainTests'),
 ('send again: undoes a pause','App/Models/EditsModel.cs','&& job.Reason is not null;',';','*SendAgainTests'),
 ('send again: undoes a cancel','App/Models/EditsModel.cs','if (job.State != TransferState.Failed) row.File.TakeSendAgain();','','*SendAgainTests'),
 ('send again: old news counts','App/Models/EditsModel.cs','row.Job = null;   // What it reports later is old news.','','*SendAgainTests'),
 ('send again: a save while paused is tried twice','App/Models/EditsModel.cs','row.File.GoesOn(); ','','*SendAgainTests'),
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
('target: not looked at first',R,"""        var into = job.Request.TargetFolder;
        if (!await IsStillInAsync(target, to, into).ConfigureAwait(false)) throw Replaced(to);
        bool overwrite""","""        var into = job.Request.TargetFolder;
        bool overwrite""",'*SyncTests'),
('target: folder made behind a link',R,"""            if (!await IsStillInAsync(target, to, into).ConfigureAwait(false)) throw Replaced(to);
            var existing""","""            var existing""",'*SyncTests'),
('target: bytes sent before the look',T,"""        await EnsureFolderAsync().ConfigureAwait(false);
        progress?""","""        progress?""",'*TransferTests'),
('target: rights given before the look',T,"""        await EnsureFolderAsync().ConfigureAwait(false);
        if (overwrite""","""        if (overwrite""",'*TransferTests'),
('target: folder in the list not guarded','App/Models/MainModel.cs','listed is null ? null : to.Source!.Join(listed, row.Name);','listed is null ? null : null;','*EditSyncTests'),
('target: link in the list refused','App/Models/MainModel.cs','row.IsLink || listed is null','listed is null','*EditSyncTests'),
('target: way up not guarded','App/Models/MainModel.cs','row.IsParent ? to.ListedParent','row.IsParent ? null','*EditSyncTests'),
('target: way up through a link not known','App/Models/PaneModel.cs','parent : await WhereAsync(parent)','parent : null','*EditSyncTests'),
('target: way up behind a link refused','App/Models/PaneModel.cs','source is RemoteSource && real == path ? parent','source is RemoteSource ? parent','*EditSyncTests'),
('target: dropped on a folder that is gone','App/Models/MainModel.cs','if (row is null || folder == LocalSource.Drives)','if (row is not null && folder == LocalSource.Drives)','*EditSyncTests'),
('target: children not guarded',R,'TargetFolder: inside','TargetFolder: null','*SyncTests'),
('target: pane does not say its folder','App/Models/MainModel.cs','if (!IsListed(to, folder, out var listedTo)) return false;','if (!IsListed(to, folder, out var listedTo)) return false; listedTo = null;','*EditSyncTests'),
('tabs: question stays behind','App/Views/SessionView.xaml.cs','new Dialogs(host, () => host.Show(this))','new Dialogs(host, () => { })','*ServerWindowTests'),
('tabs: closed one stays connected','App/Views/MainWindow.xaml.cs','var ending = view.EndAsync();','var ending = Task.CompletedTask;','*ServerWindowTests'),
('tabs: closing does not ask','App/Views/MainWindow.xaml.cs','if (!view.Model.ConfirmLeaving(Tabs.Items.Count == 1 ? "Disconnect" : "Close tab") || ','if (','*ServerWindowTests'),
('tabs: window closes without asking','App/Views/MainWindow.xaml.cs','if (!MainModel.ConfirmLeaving(Sessions.Select(v => v.Model), new Dialogs(this), "Quit")) return;','','*ServerWindowTests'),
('tabs: window asks only for the tab on screen','App/Views/MainWindow.xaml.cs','ConfirmLeaving(Sessions.Select(v => v.Model),','ConfirmLeaving([Current.Model],','*ServerWindowTests'),
('tabs: failed login leaves a tab','App/Views/MainWindow.xaml.cs','            Remove(view);\n            await view.EndAsync();','            await view.EndAsync();','*ServerWindowTests'),
('tabs: all sessions on screen','App/Views/MainWindow.xaml.cs','v == Current ? Visibility.Visible : Visibility.Collapsed;','Visibility.Visible;','*ServerWindowTests'),
('tabs: buttons in two rows','App/Views/SessionView.xaml.cs','c == hidden ? null : c.Label','c.Label','*WindowTests'),
('edit: link replaced by a file','App/Models/EditsModel.cs','if (row.IsLink) path = await source.Session.RealPathAsync(path);','','*EditSyncTests'),
('edit: large file without a question','App/Models/EditsModel.cs','entry.Size > Large &&','false &&','*EditSyncTests'),
('edit: failed save looks saved','App/Models/EditsModel.cs','            row.File.NotSaved();\n            if','            if','*EditSyncTests'),
('edit: kept both taken for the original','App/Models/EditsModel.cs','name != row.Name ? name : null','false ? name : null','*EditSyncTests'),
('edit: leaving does not warn','App/Models/EditsModel.cs','if (rows.Count == 0) return null;','return null;','*ServerWindowTests'),
('edit: remembers what it should not','App/Models/EditsModel.cs','if (answer.Remember)','if (true)','*EditSyncTests'),
('edit: asks every time','App/Models/EditsModel.cs','if (!choose && usual','if (false && usual','*EditSyncTests'),
('sync: deletes without a question','App/Models/SyncModel.cs','if (deletes.Count > 0)\n','if (false)\n','*EditSyncTests'),
('sync: no warning for a shared folder','App/Models/SyncModel.cs','(shared ? MainModel.SharedWarning : "")','""','*EditSyncTests'),
('sync: old list after a new choice','App/Models/SyncModel.cs','if (Set(ref field, value && CanDelete)) Outdate();','Set(ref field, value && CanDelete);','*EditSyncTests'),
('sync: stopped comparison offers its rows','App/Models/SyncModel.cs','            mine.Token.ThrowIfCancellationRequested();\n','','*EditSyncTests'),
('sync: space does nothing','App/Views/SyncWindow.xaml.cs','if (e.Key != Key.Space) return;','if (e.Key != Key.F24) return;','*ServerWindowTests'),
('sync: box for all not updated','App/Models/SyncModel.cs','Raise(nameof(CanRun)); Raise(nameof(AllTicked));\n    }','Raise(nameof(CanRun));\n    }','*ServerWindowTests'),
('sync: unusable name ticked for deletion','Sync/FolderSync.cs','WindowsNames.Problem(b.Name) is null, remote,','true, remote,','*SyncTests'),
('final: target changed on the way',R,'&& FileStamp.Of(now) != agreed) throw','&& false) throw','*ReplaceQueueTests'),
('final: arrived part stays',R,'if (arrived is not null && decision.Action != ConflictAction.Overwrite)','if (false)','*ReplaceQueueTests'),
('final: never stops asking',R,'if (round == Rounds)','if (round == 9)','*ReplaceQueueTests'),
('final: answer for the rest hits what was agreed',Q,'policy?.Action != ConflictAction.Cancel && entry.Replace ==','policy is null && entry.Replace ==','*ReplaceQueueTests'),
('final: copy beside takes the owner',R,'like with { Owner = null, Permissions','like with { Permissions','*ReplaceQueueTests'),
('final: copy beside open to more people',R,'like.Permissions & 0x1A4','like.Permissions','*ReplaceQueueTests'),
('final: copy beside open to our group',R,'mode & (~0x38 | (mode & 7) << 3)','mode','*ReplaceQueueTests'),
('final: rights of a lost group given to ours',T,'mode = less;','','*TransferTests'),
('final: folder in another case refused',R,'inside = await target.RealFolderAsync(to, ct).ConfigureAwait(false);','inside = target.Join(into, target.LastComponent(to));','*ReplaceQueueTests'),
('final: owner lost',T,'if (owner is { } was)','if (owner is { } was && was.Uid < -1)','*TransferTests'),
('final: refused owner not told',T,'if (ours.Uid != was.Uid) refused.Add("owner");','','*TransferTests'),
('final: group alone not tried',T,'(ours.Uid == was.Uid || !await','(true || !await','*TransferTests'),
('final: rights of a file that has gone lost',T,'like is null ? DefaultMode : like.Kind','like is null || like.Size > -1 ? DefaultMode : like.Kind','*ReplaceQueueTests'),
('final: second try forgets the rights',R,'hooks.SetReplaced(like = existing);','like = existing;','*ReplaceQueueTests'),
('final: edit does not say which rights','Editing/EditFolder.cs',', Like: _opened)',')','*EditFolderTests'),
('final: save does not know what arrived',R,'is { Kind: FileKind.File } now && now.Size == src.Size','is { Kind: FileKind.Other } now && now.Size == src.Size','*ReplaceQueueTests'),
('final: changed folder deleted','Sync/FolderSync.cs','if (now.IsDirectory && await ContentsAsync(source, path, ct).ConfigureAwait(false) != item.Contents)','if (false)','*SyncTests'),
('final: hidden names not counted','Sync/FolderSync.cs','\\0{hidden}\\0','\\0','*SyncTests'),
('final: unreadable tree offered','Sync/FolderSync.cs','catch (MacScpException e) when (e.Kind is ErrorKind.PermissionDenied or ErrorKind.NoSuchFile or ErrorKind.Local) { Tell("cannot be read, so it is not offered for deletion: " + e.Message); }','catch (MacScpException) { Add(action, reason, suggested); }','*SyncTests'),
('final: copy that is gone for a moment sent','Editing/EditFolder.cs','if (Sent is null || Now() is not { } now) return null;','if (Sent is null) return null; var now = Now() ?? new(0, default);','*EditFolderTests'),
('final: handed back job has no retries left',Q,'entry.Failures = 0;   // They were','// They were','*.QueueTests'),
('final: unfinished opening stays','Editing/EditFolder.cs','if (file.Sent is null) foreach','if (false) foreach','*EditFolderTests'),
('final: paused save says nothing','App/Models/EditsModel.cs','row.Tell((row.IsHere ? "Not saved to the server: paused"','if (!row.IsHere) row.Tell((row.IsHere ? "Not saved to the server: paused"','*OfflineEditTests'),
('final: paused save not tried again','App/Models/EditsModel.cs','if (row.File.SavedWhileWaiting()) SendAgain(row);','','*OfflineEditTests'),
('final: paused save cannot go on','App/Models/EditsModel.cs','queue.Resume(job); break;','break;','*OfflineEditTests'),
('final: stopped opening forgotten at once','App/Models/EditsModel.cs','if (!row.IsHere && queue.Snapshot()','if (false && queue.Snapshot()','*EditSyncTests'),
('final: failed opening cannot be tried again','App/Models/EditsModel.cs','if (!open.IsProblem || open.IsHere) return;','return;','*EditSyncTests'),
('final: old session ends the new edits','App/Models/MainModel.cs','Edits.End(edits);','Edits.End([.. Edits.Rows]);','*EditSyncTests'),
('final: warning does not say what is lost','App/Models/EditsModel.cs','So save and close the files in the editor first.','','*EditSyncTests'),
('final: synchronise twice at once','App/Models/SyncModel.cs','IsBusy = true;   // From here on','// From here on','*EditSyncTests'),
('final: stop before the question ignored','App/Models/SyncModel.cs','if (mine.IsCancellationRequested) return false;','','*EditSyncTests'),
('final: last tab goes','App/Views/MainWindow.xaml.cs','if (Tabs.Items.Count == 1) { await view.Model.DisconnectAsync(); return; }','','*ServerWindowTests'),
('final: two questions at once','App/Views/Dialogs.cs','OneQuestion = new(1);','OneQuestion = new(9);','*ServerWindowTests'),
('window: reason for a refused name not read out','App/Views/Dialogs.cs','if (why.Text != before) why.Announce();','','*WindowTests'),
('queue: late refusal fails a small file',Q,' || _logins != logins;',';','*QueueTests'),
('queue: knocks for each job',Q,'                    else if (noConnection && others && _working > 1) Leave();   // Before a retry, or this worker would knock again for each job.\n','','*QueueTests'),
('queue: one worker after an outage',Q,'            StartWorkers();\n            Wake();\n        }','            Wake();\n        }','*QueueTests'),
('queue: cancel for all misses a folder being read',Q,'? TransferState.Cancelled : stopped ? entry.StopAs : TransferState.Queued;','? TransferState.Queued : TransferState.Queued;','*QueueTests'),
# From the review of the window.
('window: click scrolls the list first','App/Views/PaneView.xaml.cs','if (!List.IsKeyboardFocusWithin && RowAt(e.OriginalSource) is null) List.Focus();','if (!List.IsKeyboardFocusWithin) FocusList();','*WindowTests'),
('window: large selection counted row by row','App/Views/PaneView.xaml.cs','List.SelectOnly(rows);','List.SelectedItems.Clear(); foreach (var r in rows) List.SelectedItems.Add(r);','*WindowTests'),
('window: late folder fills a disconnected pane','App/Models/PaneModel.cs','(_loading, IsBusy) = (null, false);','','*PaneTests'),
('window: disconnect leaves a new connection open','App/Models/MainModel.cs','_connecting?.Cancel();','','*MainTests'),
('window: paused transfers dropped without asking','App/Models/TransfersModel.cs',' || j is { State: TransferState.Paused, IsLeftOver: false }','','*MainTests'),
('window: commands ignore the cursor row','App/Views/PaneView.xaml.cs','Current is { IsParent: false } row ? [row] : []','[]','*ServerWindowTests'),
('window: commands take the way up','App/Views/PaneView.xaml.cs','Current is { IsParent: false } row ? [row] : []','Current is { } row ? [row] : []','*ServerWindowTests'),
('window: state of a transfer not read out','App/Views/SessionView.xaml','{Binding Spoken}','{Binding}','*WindowTests'),
('window: error in a pane not read out','App/Views/PaneView.xaml.cs','ErrorText.Announce();','{ }','*WindowTests'),
('window: login problem not read out','App/Views/LoginWindow.xaml.cs','ProblemText.Announce();','{ }','*WindowTests'),
('window: switch that is on not shown','App/Themes/Styles.xaml','<Trigger Property="AutomationProperties.ItemStatus" Value="on">','<Trigger Property="AutomationProperties.ItemStatus" Value="never">','*WindowTests'),
('window: selected row invisible with a contrast theme','App/Themes/Contrast.xaml','"HereTint" Color="{DynamicResource {x:Static SystemColors.HighlightColorKey','"HereTint" Color="{DynamicResource {x:Static SystemColors.WindowColorKey','*WindowTests'),
('window: reason of a pause not shown','App/Models/TransfersModel.cs',' + (Job.Reason is { } why ? ": " + why : "")','','*WindowTests'),
('window: pause for a reason is no problem','App/Models/TransfersModel.cs','TransferState.Done or TransferState.Paused, Reason','TransferState.Done, Reason','*WindowTests'),
('new file replaces one on the PC',L,'if (Exists(Checked(path))) throw MacScpException.AlreadyExists(path);\n        new FileStream(path, FileMode.CreateNew)','new FileStream(path, FileMode.Create)','*LocalSourceTests'),
('move: into itself is tried','App/Models/MainModel.Commands.cs','cannot be moved into itself.")','x")','*CommandTests'),
('move: folder may have been swapped','App/Models/MainModel.Commands.cs','await EnsureSameAsync(source, path, folder);\n                await source.RenameAsync','await source.RenameAsync','*CommandTests'),
('move: goes to what Windows calls the real folder','App/Models/MainModel.Commands.cs','pane.Side == Side.Local ? there : real','real','*CommandTests'),
('select: takes out instead of adding','App/Models/MainModel.Commands.cs','if (add) names.Add','if (!add) names.Add','*CommandTests'),
('size: counts the folder itself','App/Models/MainModel.Commands.cs','rows.Count == 1 ? 1 : 0','0','*ServerWindowTests'),
('size: links are followed','Files/FileTree.cs','if (e.IsDirectory) { open.Push','if (e.IsDirectory || e.Kind == FileKind.Symlink) { open.Push','*FileTreeTests'),
('rights: links are followed','Files/FileTree.cs','entries.Where(e => e.Kind != FileKind.Symlink)','entries','*FileTreeTests'),
('rights: others can write while a tree changes','Files/FileTree.cs','(before & after & 0x1ED)','(before & after & 0x1FF)','*FileTreeTests'),
('rights: folder open to others too early','Files/FileTree.cs','await source.Session.ChmodAsync(path, WhileInside(before, after), ct)','await source.Session.ChmodAsync(path, after | 0x140, ct)','*FileTreeTests'),
('rights: shut folder not opened','Files/FileTree.cs','await source.Session.ChmodAsync(path, WhileInside(before, after), ct)','if (false) await source.Session.ChmodAsync(path, WhileInside(before, after), ct)','*FileTreeTests'),
('rights: a folder of someone else is entered','Files/FileTree.cs','await source.Session.ChmodAsync(path, WhileInside(before, after), ct)','if (WhileInside(before, after) != before) await source.Session.ChmodAsync(path, WhileInside(before, after), ct)','*FileTreeTests'),
('rights: root goes into folders of others','Files/FileTree.cs','!= found.Owner?.Uid)','!= found.Owner?.Uid && false)','*FileTreeTests'),
('rights: unknown who can write, and no question','App/Models/MainModel.cs','return true; }   // Not known','return false; }   // Not known','*CommandTests'),
('rights: files run as the group of the folder','Files/FileTree.cs','int plain = mode & 0x1FF;','int plain = mode;','*FileTreeTests'),
('rights: folders inside lose what is special','Files/FileTree.cs','(special ?? before & 0xE00)','(special ?? 0)','*FileTreeTests'),
('rights: the tree of a shared folder without a question','App/Models/MainModel.cs','inside && await IsSharedAsync','false && await IsSharedAsync','*CommandTests'),
('rights: root is not warned about folders of someone else','App/Models/MainModel.cs','e.Owner is { Uid: not 0 }','false','*CommandTests'),
('rights: a chosen folder open to all without a question','App/Models/MainModel.cs','shared = shared || await IsSharedAsync(remote, source','shared = shared && await IsSharedAsync(remote, source','*CommandTests'),
('bookmarks: written over when unreadable','App/Models/Bookmarks.cs','catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)','catch (Exception e) when (e is not JsonException)','*CommandTests'),
('bookmarks: the same for every user','App/Models/Bookmarks.cs','$"{site.Username}@','$"@','*CommandTests'),
('queue: every job looked at for each job',Q,'foreach (var e in _queued)\n','foreach (var e in _entries.Where(e => e.Job.State == TransferState.Queued || Looked++ < 0))\n','*.QueueTests'),
('queue: the last job goes first',Q,'a.Order.CompareTo(b.Order)','b.Order.CompareTo(a.Order)','*.QueueTests'),
('queue: end of a job not counted',Q,'if (now == 0) _active.Remove(e.Job.Root); else','if (now == 0 && e.Job.State != TransferState.Running) _active.Remove(e.Job.Root); else','*.QueueTests'),
('queue: folders of a move wait for jobs that are done',Q,'> _running.Count(e => e.Finishing && e.Job.Root == entry.Job.Root)','> 0','*.QueueTests'),
('list: counts not kept',"App/Models/TransfersModel.cs",'{ Tally(row, -1); removed.Add(row); }','removed.Add(row);','*TransfersTests'),
('list: running row counted twice',"App/Models/TransfersModel.cs",'if (by > 0) _running.Add(row); else _running.Remove(row);','_running.Add(row);','*TransfersTests'),
('link: question does not know it',R,'existing.Kind == FileKind.Symlink), ct)','false), ct)','*.QueueTests'),
('link: answer about a file counts for links',Q,'queue._answers.TryGetValue((entry.Job.Batch, info.DestinationIsLink), out','queue._answers.TryGetValue((entry.Job.Batch, false), out','*LinkQueueTests'),
('link: cancel for all means one kind',Q,'if (decision.Action == ConflictAction.Cancel) queue._answers[','if (false) queue._answers[','*.QueueTests'),
('link: taken for the agreed file',Q,' && entry.ReplaceLink == info.DestinationIsLink','','*LinkQueueTests'),
('link: put in the place of the agreed file on the way',R,'now is not null && now.Kind != agreedKind ||','','*LinkQueueTests'),
('link: to a folder of this PC not replaced',T,'bool folderLink = overwrite && IsLinkToFolder(local);','bool folderLink = false;','*LinkQueueTests'),
('link: folder in its place goes',T,'if (folderLink && IsLinkToFolder(local)) Dir','if (folderLink) Dir','*LinkQueueTests'),
('link: mounted drive taken for one',T,'linkTarget.Contains("Volume{", StringComparison.OrdinalIgnoreCase)','false','*LinkQueueTests'),
('link: box for the rest does not name links','App/Views/Dialogs.cs','info.DestinationIsLink ? "other links"','false ? "other links"','*ServerWindowTests'),
('list of a swapped folder used',R,'if (real is not null && await source.RealFolderAsync(from, ct).ConfigureAwait(false) != real) throw Replaced(from);','','*.QueueTests'),
# Picked links. Each of these stays in the folders of its test: what the links lead to is there, or is only looked up and never transferred.
('picked link: moved',"Transfers/PickedLink.cs",'if (request.Move) return','if (false) return','*PickedLinkTests'),
('picked link: folder around it taken',"Transfers/PickedLink.cs",'when Holds(','when real.Length == 0 && Holds(','*PickedLinkTests'),
('picked link: its own name not checked',"Transfers/PickedLink.cs",'if (!upload && WindowsNames.Problem(name)','if (false && WindowsNames.Problem(name)','*PickedLinkTests'),
('picked link: another folder than the one in the list',"Transfers/PickedLink.cs",'if (sourceFolder is not null && around != sourceFolder)','if (false)','*PickedLinkTests'),
('picked link: target swapped while it waits',"Transfers/PickedLink.cs",'IsDirectory = found.IsDirectory }, folder)','IsDirectory = found.IsDirectory }, null)','*PickedLinkTests'),
('picked link: folder on the way to it swapped',R,'if (NeedsRealFolder(job) || job.SourceFolder is not null)','if (NeedsRealFolder(job))','*PickedLinkTests'),
('picked link: refused one is started',Q,'State = p.Refused is null ?','State = true ?','*PickedLinkTests'),
('picked link: not looked up','App/Models/TransfersModel.cs','if (!all.Exists(p => p.IsLink))','if (all.Count > 0)','*PickedLinkTests'),
('picked link: dropped one not looked up','App/Models/MainModel.cs','.Attributes.HasFlag(System.IO.FileAttributes.ReparsePoint)','.Attributes.HasFlag(System.IO.FileAttributes.Offline)','*PickedLinkTests'),
('folder on a link: written through it',R,'if (existing is { IsDirectory: true }) break;','if (existing is { IsDirectory: true } or { Kind: FileKind.Symlink }) break;','*PickedLinkTests'),
('folder on a link: another one is removed',R,'ConfigureAwait(false) == existing) await','ConfigureAwait(false) is not null) await','*PickedLinkTests'),
('folder on a link: never stops asking',R,'if (round > Rounds)','if (round > 9)','*PickedLinkTests'),
('folder on a link: new name forgotten',R,'        if (job.DestinationName is { } renamed) to = target.Join(target.Parent(to), renamed);\n        RefuseBadLocalName(job, to);\n        var src','        RefuseBadLocalName(job, to);\n        var src','*PickedLinkTests'),
('folder on a link: question says file','App/Views/Dialogs.cs','info.SourceIsFolder ? "folder"','false ? "folder"','*ServerWindowTests'),
('link: question does not say it','App/Views/Dialogs.cs','info.DestinationIsLink ? $','info.DestinationIsLink && info.Name.Length == 0 ? $','*ServerWindowTests'),
# Files dragged to Explorer. The defects in the names run only against a test that lists, never against one that lets the shell write.
('dragged link offered','Transfers/OfferedFiles.cs','FileKind.Symlink => "a link, which is not followed",','','*OfferedFilesTests'),
('dragged name not checked','Transfers/OfferedFiles.cs','WindowsNames.Problem(e.Name) ?? (name','(name','*OfferedFilesTests'),
('dragged path too long','Transfers/OfferedFiles.cs','name.Length > MaxName ?','name.Length > 100000 ?','*OfferedFilesTests'),
('dragged twin names','Transfers/OfferedFiles.cs','taken.Add(e.Name) ? null','taken.Add(e.Name) || name != "" ? null','*OfferedFilesTests'),
('dragged refused login repeated','Transfers/OfferedFiles.cs','lock (_lock) _refused = e; throw;','throw;','*OfferedFilesTests'),
('dragged login asked again after a no','Transfers/OfferedFiles.cs','ErrorKind.LoginCancelled or ','','*OfferedFilesTests'),
('dragged idle connection stays','Transfers/OfferedFiles.cs','Environment.TickCount64 - _lastUse < IdleLimit.TotalMilliseconds','_busy == 0','*OfferedFilesTests'),
('dragged closed folder ends all','Transfers/OfferedFiles.cs','when (!IsBroken(e)) {','when (e is null) {','*OfferedFilesTests'),
('dragged file changed in a pause','Transfers/OfferedStream.cs','(was.Size != found.Size || was.Modified != found.Modified)','found.Size < 0','*OfferedFilesTests'),
('dragged file read ahead without end','Transfers/OfferedStream.cs','pauseWriterThreshold: Ahead, resumeWriterThreshold: Ahead / 2','pauseWriterThreshold: 0, resumeWriterThreshold: 0','*OfferedFilesTests'),
('dragged broken connection kept','Transfers/OfferedStream.cs','_files.Drop(session); throw;','throw;','*OfferedFilesTests'),
('dragged read not stopped','Transfers/OfferedStream.cs','run.Cancel.Cancel();','','*OfferedFilesTests'),
('dragged link read','Sftp/SftpSession.Read.cs','if (found.Kind != FileKind.File) throw','if (found.Kind == FileKind.Directory) throw','*OfferedFilesTests'),
('dragged file ends early in silence','Sftp/SftpSession.Read.cs','if (n == 0) throw','if (n == 0) break; if (n < 0) throw','*OfferedFilesTests'),
('drag asks the server on its way','App/Shell/VirtualFiles.cs','_dropped ? files.ListAsync()','files.Top is not null ? files.ListAsync()','*DragOutTests'),
('drag gives contents on its way','App/Shell/VirtualFiles.cs','if (!_dropped) throw new COMException(null, FormatError);','','*DragOutTests'),
('drag without mark of the web','App/Shell/VirtualFiles.cs','Copy = 1, Internet = 3','Copy = 1, Internet = 0','*DragOutTests'),
('drag error looks like the end','App/Shell/VirtualFiles.cs','catch (Exception e) { return Code(e); }','catch { return 1; }','*DragOutTests'),
('drag served by the UI thread','App/Shell/VirtualFiles.cs','VirtualFiles(OfferedFiles files) : StandardOleMarshalObject, ','VirtualFiles(OfferedFiles files) : ','*DragOutTests'),
('drag logs in on its own','App/Models/MainModel.DragOut.cs','new OfferedFiles(opener.OpenForDragAsync,','new OfferedFiles(async ct => { var s = new MacSCP.Core.Sftp.SftpSession(_settings!); await s.ConnectAsync(ct); return s; },','*DragOutLoginTests'),
('drag keeps its connection','App/Shell/VirtualFiles.cs','{ _running = false; files.Rest(); }','{ _running = false; }','*DragOutTests'),
('drag size over 4 GB cut','App/Shell/VirtualFiles.cs','(uint)(e.Size >> 32)','0u','*DragOutTests'),
('drag: another program gets no mark','App/Shell/VirtualFiles.cs','Copy = 1, Internet = 3','Copy = 1, Internet = 0','*DragOutProcessTests'),
('drag: another program gets an empty folder','App/Shell/VirtualFiles.cs','_dropped ? files.ListAsync().GetAwaiter().GetResult() : files.Top','files.Top','*DragOutProcessTests'),
('drag from the server not known to the other pane','App/Views/PaneView.xaml.cs',' ?? Shell.VirtualFiles.From','','*DragOutTests'),
('orphans: never removed',R,'foreach (var old in older) if','foreach (var old in older.Take(0)) if','*PartFileTests'),
('orphans: folder not looked at',"Transfers/PartFiles.cs",'e.Kind == FileKind.File && IsPart(e.Name)','false','*PartFileTests'),
('orphans: own part not remembered',"Transfers/PartFiles.cs",'            Add(_folders[key], mine);   // This','            if (_folders[key].Count == 0) Add(_folders[key], mine); else return [];   // This','*PartFileTests'),
('orphans: file in use removed',"Files/NativeFile.cs",'delete | FileReadAttributes, 0, 0, OpenExisting, OpenReparsePoint, 0);\n        byte','delete | FileReadAttributes, 7, 0, OpenExisting, OpenReparsePoint, 0);\n        byte','*PartFileTests'),
('orphans: linked file removed',"Files/NativeFile.cs",'info.Links == 1 && Set','info.Links > 0 && Set','*PartFileTests'),
('orphans: any name taken for a part',"Transfers/PartFiles.cs",'PairLength + VersionLength).IndexOfAnyExcept("0123456789abcdef") < 0','PairLength + VersionLength).Length > 0','*PartFileTests'),
('before: never named',R,'names.Add(target.LastComponent(old))','_ = old','*PartFileTests'),
('before: told every time',"Transfers/PartFiles.cs",'names.RemoveAll(mine.Contains);','','*PartFileTests'),
('before: named though it is gone',R,'if (await target.FindAsync(old, ct).ConfigureAwait(false) is { Kind: FileKind.File }) names','names','*PartFileTests'),
('before: folder named as a part',R,'FindAsync(old, ct).ConfigureAwait(false) is { Kind: FileKind.File }','FindAsync(old, ct).ConfigureAwait(false) is not null','*PartFileTests'),
('before: name without an id not known',"Transfers/PartFiles.cs",'if (name == target.LastComponent(SftpSession.PartPath(to))) return true;','','*PartFileTests'),
('before: part of another target named',"Transfers/PartFiles.cs",' && name == target.LastComponent(SftpSession.PartPath(to, name.Substring(id, PairLength)))','','*PartFileTests'),
('before: cut name not known',"Transfers/PartFiles.cs",'name == target.LastComponent(SftpSession.PartPath(to, name.Substring(id, PairLength)))','name.StartsWith(target.LastComponent(to) + ".", StringComparison.Ordinal) && id == target.LastComponent(to).Length + 1','*PartFileTests'),
('before: all of many named',R,'names.Take(3)','names','*PartFileTests'),
('orphans: recent part on the server removed',T,'|| written.Modified - old.Modified < 4 * Settings.OperationTimeout','','*PartFileTests'),
('orphans: part that is not private removed',T,'old || (old.Permissions & OthersMask) != 0','old','*PartFileTests'),
('orphans: part of somebody else removed',T,'owner.Uid != written.Owner?.Uid','owner.Uid < 0','*PartFileTests'),
('part of another file resumed',R,'job.Request.Direction, from, to);','job.Request.Direction, to);','*QueueTests'),
('queue: part file shared by two copies',R,'job.Request.Direction, from, to);','job.Request.Direction, from);','*QueueTests'),
('dragclose: use not counted','Transfers/OfferedFiles.cs','_inUse = true;','','*OfferedFilesTests'),
('dragclose: silent reader counts for ever','Transfers/OfferedFiles.cs','_watch ??= new(_ => RestWhenIdle(), null, IdleLimit / 4, IdleLimit / 4);','','*OfferedFilesTests'),
('dragclose: end of Explorer not noticed','Transfers/OfferedFiles.cs','_connects, _inUse) = (null, null, new(), false);','_connects) = (null, null, new());','*OfferedFilesTests'),
('dragclose: failed list counts as a copy','Transfers/OfferedFiles.cs','Refuse(e); Rest(); throw;','Refuse(e); throw;','*OfferedFilesTests'),
('dragclose: logs in again after the end','Transfers/OfferedFiles.cs','_ended |= forGood;','','*OfferedFilesTests'),
('dragclose: late connection stays open','Transfers/OfferedFiles.cs','if (_connects == stop) return _session = made;','return _session = made;','*OfferedFilesTests'),
('dragclose: attempt to connect not stopped','Transfers/OfferedFiles.cs','_connect(both.Token)','_connect(ct)','*OfferedFilesTests'),
('dragclose: no question','App/Models/MainModel.cs','dragged = all.Exists(s => s.IsCopyingOut)','dragged = false','*DragOutEndingTests'),
('dragclose: copy goes on after disconnecting','App/Models/MainModel.cs','var dragged = EndOffersAsync();','var dragged = Task.CompletedTask;','*DragOutEndingTests'),
('dragclose: upgrade does not wait','App/Models/MainModel.Ending.cs',' || s.IsCopyingOut','','*DragOutEndingTests'),
('mark: download not marked',T,'                NativeFile.MarkAsForeign(part);','                ','*MarkOfTheWebTests'),
('mark: only once all bytes are here',T,'NativeFile.MarkAsForeign(part);   // Before','if (done == total) NativeFile.MarkAsForeign(part);   // Before','*MarkOfTheWebTests'),
('mark: changes the time of the file',T,'                File.SetLastWriteTimeUtc(file, info.Modified.UtcDateTime);\n            }\n            if (overwrite','                File.SetLastWriteTimeUtc(file, info.Modified.UtcDateTime);\n            }\n            NativeFile.MarkAsForeign(part);\n            if (overwrite','*MarkOfTheWebTests'),
('mark: a disk without streams stops the download',"Files/NativeFile.cs",'catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { }','catch (NotSupportedException) { }','*MarkOfTheWebTests'),
('mark: tells the server',"Files/NativeFile.cs",'ZoneId=3\\r\\n"','ZoneId=3\\r\\nHostUrl=sftp://server/\\r\\n"','*MarkOfTheWebTests'),
('kept: starts by itself',Q,'Add(job.State is TransferState.Failed ? job : job with { State = TransferState.Paused })','Add(job with { State = TransferState.Queued })','*KeptTransfersTests'),
('kept: folder of the source forgotten',"Transfers/KeptTransfers.cs",'j.Request.TargetFolder, j.SourceFolder, j.DestinationName,','j.Request.TargetFolder, null, j.DestinationName,','*KeptTransfersTests'),
('kept: folder of the target forgotten',"Transfers/KeptTransfers.cs",'j.Request.TargetFolder, j.SourceFolder, j.DestinationName,','null, j.SourceFolder, j.DestinationName,','*KeptTransfersTests'),
('kept: a missing guard is read as unknown',"Transfers/KeptTransfers.cs",'RespectRequiredConstructorParameters = true','RespectRequiredConstructorParameters = false','*KeptTransfersTests'),
('kept: moved folders forgotten',Q,'known.Add(folder);\n            }\n            return true;','known.ToString();\n            }\n            return true;','*KeptTransfersTests'),
('kept: for any server',"Transfers/KeptTransfers.cs",'seen is null ? !broken : !Owner(seen).Is(_owner)','seen is null && !broken','*KeptTransfersTests'),
('kept: taken from a running app',"Transfers/KeptTransfers.cs",'FileAccess.Write, FileShare.Delete, 1,','FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 1,','*KeptTransfersTests'),
('kept: twice after an end in between',Q,'if (!_byId.ContainsKey(job.Id)) Add(','if (_byId.ContainsKey(job.Id)) Add(job with { Id = Guid.NewGuid() }); else Add(','*KeptTransfersTests'),
('kept: newer list taken for damaged',"Transfers/KeptTransfers.cs",'version > FormatVersion) return null;','version > 99) return null;','*KeptTransfersTests'),
('kept: steered name accepted',"Transfers/KeptTransfers.cs","j.DestinationName?.AsSpan().ContainsAny('/', '\\0') != true",'true','*KeptTransfersTests'),
('kept: written for progress',Q,'                if (done > entry.Furthest)','                queue.Revision++;\n                if (done > entry.Furthest)','*KeptTransfersTests'),
('kept: only written at the end',"Transfers/KeptTransfers.cs",'            Save();\n            // With','            // With','*KeptTransfersTests'),
('kept: finished ones too',Q,'is not (TransferState.Done or TransferState.Skipped or TransferState.Cancelled))]','is not TransferState.Done)]','*KeptTransfersTests'),
('kept: failure to write not said',"Transfers/KeptTransfers.cs",'IsWorking = _lock is not null;','IsWorking = true;','*KeptTransfersTests'),
('kept: edits too','App/Models/MainModel.Queue.cs','r => !r.LocalPath.StartsWith(edits, StringComparison.OrdinalIgnoreCase)','r => true','*KeptTransfersTests'),
('kept: leaving asks about untouched ones','App/Models/TransfersModel.cs','IsLeftOver: false }','Attempts: >= 0 }','*KeptTransfersTests'),
('kept: nobody says that it is a move','App/Models/TransfersModel.cs','IsOldMove => Job.IsLeftOver && Job.Request.Move;','IsOldMove => false;','*KeptTransfersTests'),
('kept: saved before the queue has ended','App/Models/MainModel.cs','        if (queue is not null) await queue.DisposeAsync();\n        if (kept is not null) await kept.DisposeAsync();','        if (kept is not null) _ = kept;\n        if (queue is not null) await queue.DisposeAsync();','*KeptTransfersTests'),
('kept: later failure to write not said',"Transfers/KeptTransfers.cs",'{ return IsWorking = false; }','{ return false; }','*KeptTransfersTests'),
('kept: old ones come back',"Transfers/KeptTransfers.cs",'now - Since(j) <= KeptFor','now - Since(j) <= 99 * KeptFor','*KeptTransfersTests'),
('kept: each look makes it younger',"Transfers/KeptTransfers.cs",'j.IsLeftOver && _since','j.Id == default && _since','*KeptTransfersTests'),
('kept: date of a long run is old',"Transfers/KeptTransfers.cs",'if (_time.GetUtcNow() - _savedAt > TimeSpan.FromDays(1)) _saved = -1;','','*KeptTransfersTests'),
('kept: list without dates is new',"Transfers/KeptTransfers.cs",'(j.Since ?? written)','(j.Since ?? now)','*KeptTransfersTests'),
('kept: moved folder of old ones stays',"Transfers/KeptTransfers.cs",'content.MovedFolders.Where(f => roots.Contains(f.Root))','content.MovedFolders','*KeptTransfersTests'),
('kept: no limit',"Transfers/KeptTransfers.cs",'if (over > 0) jobs','if (over < 0) jobs','*KeptTransfersTests'),
('kept: left out in silence',"Transfers/KeptTransfers.cs",'.Select(Pack)], over);','.Select(Pack)]);','*KeptTransfersTests'),
('kept: failed last save not known',"Transfers/KeptTransfers.cs",'IsLost = !saved &&','IsLost = false &&','*KeptTransfersTests'),
('kept: failed last save not told','App/Models/MainModel.cs','_listIsLost |= kept is { IsLost: true };','','*KeptTransfersLimitTests'),
('kept: quitting does not wait for the reader','App/Views/MainWindow.xaml.cs','m.IsQuitting = true;','m.IsQuitting = false;','*KeptTransfersLimitTests'),
('kept: quitting does not tell','App/Views/MainWindow.xaml.cs','MainModel.TellLostLists(models, new Dialogs(this));','','*KeptTransfersLimitTests'),
('kept: question promises all','App/Models/MainModel.Queue.cs','TooMany: > 0','TooMany: < 0','*KeptTransfersLimitTests'),
('kept: old ones gone in silence','App/Models/MainModel.Queue.cs','if (gone.Count > 0) _dialogs','if (gone.Count < 0) _dialogs','*KeptTransfersLimitTests'),
('left copy: another server gets the copy','Editing/Leftovers.cs','if (server is not null && !server.Is(record?.Origin)) return null;','','*LeftoverTests'),
('left copy: another port is the same server','Editing/Leftovers.cs',' && Port == other.Port','','*LeftoverTests'),
('left copy: another user is the same server','Editing/Leftovers.cs',' && User == other.User','','*LeftoverTests'),
('left copy: case of the server name matters','Editing/Leftovers.cs','StringComparison.OrdinalIgnoreCase) && Port','StringComparison.Ordinal) && Port','*LeftoverTests'),
('left copy: kept at the start means never sent','Editing/Leftovers.cs','if (server is null || record.KeptAfterLogin','if (true || record.KeptAfterLogin','*LeftoverTests'),
('left copy: asked at each login','Editing/Leftovers.cs','server is null || record.KeptAfterLogin','server is null','*LeftoverTests'),
('left copy: unusable copy offered','Editing/Leftovers.cs','return server is null || left.CanSend ? left : null;','return left;','*LeftoverTests'),
('left copy: copy that is gone is sent','Editing/Leftovers.cs','CanSend ? new(_note, _record!) : null','new(_note, _record!)','*LeftoverTests'),
('left copy: rights forgotten','Editing/EditFolder.cs','            ServerMode = _opened.Permissions, ServerUid = _opened.Owner?.Uid, ServerGid = _opened.Owner?.Gid });','            });','*LeftoverTests'),
('left copy: unknown rights are open','Editing/EditFolder.cs','NoRights = 0x180','NoRights = 0x1B6','*LeftoverTests'),
('left copy: change on the server not seen','Editing/EditFolder.cs','Server = FileStamp.Of(_opened);\n        (_seen, Sent)','Server = Nothing;\n        (_seen, Sent)','*LeftoverTests'),
('left copy: row stays after it arrived','App/Models/EditsModel.cs','if (row.IsOnlySent && !row.File.HasUnsent) { Forget(row); return; }','','*LeftoverSendTests'),
('left copy: row goes while the editor is open','App/Models/EditsModel.cs','        row.IsOnlySent = false;\n        Start(','        Start(','*LeftoverSendTests'),
('left copy: sent to whoever is connected by then','App/Models/MainModel.Leftovers.cs','if (Transfers.Queue == queue) foreach','foreach','*LeftoverSendTests'),
('left copy: offered before the login','App/Models/LeftoversModel.cs','public bool CanSend => canSend;','public bool CanSend => true;','*LeftoverSendDialogTests'),
('left copy: keep after the login asks again','App/Models/LeftoversModel.cs','Keep(afterLogin: canSend)','Keep()','*LeftoverSendTests'),
('left copy: login does not ask','App/Views/SessionView.xaml.cs','        await _model.OfferLeftoversAsync();\n','','*ServerWindowTests'),
('drop: the last move decides','App/Views/PaneView.xaml.cs','var folder = FolderAt(e)?.Content','var folder = _dropRow?.Content','*ServerWindowTests'),
('drag limits: long paths not told','Transfers/OfferedFiles.cs','if (_tooLong.Count > 0)','if (_tooLong.Count < 0)','*OfferedFilesTests'),
('drag limits: told at each try','Transfers/OfferedFiles.cs','_refusalTold |= tell;','','*OfferedFilesTests'),
('drag limits: told after the no of the user','Transfers/OfferedFiles.cs',' && e.Kind != ErrorKind.LoginCancelled','','*OfferedFilesTests'),
('drag limits: told after the end','Transfers/OfferedFiles.cs','!_refusalTold && !_ended &&','!_refusalTold &&','*OfferedFilesTests'),
('drag limits: only the pane says it','App/Models/MainModel.DragOut.cs','if (Remote.Source == source) _dialogs.Error(','if (Remote.Source is null) _dialogs.Error(','*DragOutRefusedTests'),
('drag leave: crashed program counts','App/Shell/VirtualFiles.cs','0 => false, 258','0 => null, 258','*DragOutTakerTests'),
('drag leave: waiting program does not count','App/Shell/VirtualFiles.cs','258 => true','258 => null','*DragOutTakerTests'),
('drag leave: nobody asks for the program','Transfers/OfferedFiles.cs','if (Taker?.Invoke() is { } copies) return copies;','','*OfferedFilesTests'),
('drag leave: counts after the disconnect','Transfers/OfferedFiles.cs','lock (_lock) if (_ended) return false;','','*OfferedFilesTests'),
('drag mark: only the first item','App/Shell/VirtualFiles.cs','new Span<int>(m, count).Fill(Internet)','*(int*)m = Internet','*DragOutProcessTests'),
('drag mark: asks the server while the mouse moves','App/Shell/VirtualFiles.cs','int count = Items().Count;','int count = files.ListAsync().GetAwaiter().GetResult().Count;','*DragOutTests'),
('drag leave: a program that took the files and asked nothing yet does not count','App/Shell/VirtualFiles.cs',' files.Taken();','','*DragOutTests'),
('drag leave: taken says nothing','Transfers/OfferedFiles.cs','public void Taken() => Use().Dispose();','public void Taken() { }','*OfferedFilesTests'),
('drag leave: counts after the end','App/Shell/VirtualFiles.cs','!_running ? null : ','','*DragOutTakerTests'),
('refresh: list jumps to the cursor','App/Views/PaneView.xaml.cs','if (stay is { } offset) Scroll','if (stay is { } offset && offset < 0) Scroll','*WindowTests'),
('refresh: another order does not show the cursor','App/Views/PaneView.xaml.cs','keepCursor && _shown == showing','keepCursor && _shown.Path == showing.Path','*WindowTests'),
('refresh: cursor in sight is lost','App/Views/PaneView.xaml.cs','&& !(_cursor.Path == _pane.Path && _cursor.Index >=','&& !(_cursor.Path is null && _cursor.Index >=','*WindowTests'),
# A folder directly below a root. The tests use a recorder, or a folder in the container that the user sees as "/".
('top: folders of a system in the root not seen','Files/PosixPath.cs','home == "/" && !names.Any(n => OfASystem.Contains(n, StringComparer.OrdinalIgnoreCase) || IsDrive(n))','home == "/" && !names.Any(IsDrive)','*PathRuleTests'),
('top: drives in the root not seen','Files/PosixPath.cs',' || IsDrive(n))',')','*PathRuleTests'),
('top: root of somebody else','Files/PosixPath.cs','home == "/" && !names','!names','*PathRuleTests'),
('top: unreadable root taken for the own','Files/RemoteSource.cs','{ return false; }   // Not known','{ return true; }   // Not known','*RemoteSourceTests'),
('top: server folder without its full path','Files/RemoteSource.cs','!(namedInFull && await','!(await','*RemoteSourceTests'),
('top: local folder without its full path',L,'else if (namedInFull && IsTop','else if (IsTop','*LocalSourceTests'),
('top: system folder of Windows',L,' && !found.Attributes.HasFlag(FileAttributes.System)','','*PathRuleTests'),
('top: disk without Recycle Bin',L,'found.Drive == DriveType.Fixed && ','','*PathRuleTests'),
('top: drive that is another name for a folder',L,'&& string.Equals(found.RealPath,','&& !string.Equals(found.RealPath, "?" +','*PathRuleTests'),
('top: drive of Windows',L,'&& !string.Equals(Path.GetPathRoot(plain),','&& !string.Equals("?" + Path.GetPathRoot(plain),','*PathRuleTests'),
('top: full path not told','App/Models/MainModel.cs','if (tops.Count > 0) text =','if (tops.Count > 99) text =','*MainTests'),
('top: agreed path not passed on','App/Models/MainModel.cs','namedInFull: tops.Contains(target))','namedInFull: false)','*MainTests'),
('top: more than the question can name','App/Models/MainModel.cs','if (tops.Count > MaxNamed) tops = [];','','*MainTests'),
# Names that are not UTF-8.
('utf8: unreadable name sent',S,'if (!CanSend(path)) throw NotUtf8(path);','','*FileOperationTests'),
('utf8: unreadable new name sent',F,'!CanSend(to) ? throw NotUtf8(to) : ','','*FileOperationTests'),
('utf8: folder half emptied',F,'FirstOrDefault(c => !CanSend(c.Name))','FirstOrDefault(c => c.Name.Length == 0)','*FileOperationTests'),
('utf8: unreadable target of a link not explained',S,'DecoderFallbackException or EncoderFallbackException =>','EncoderFallbackException =>','*FileOperationTests'),
# Dragged files and the queue on a server with one session for each login.
('login: a lent connection is not replaced','Sftp/SessionOpener.cs','g.Session.Shared == own && g.Use != use','g.Session.Shared == null && g.Use != use','*OneTimeCodeTests'),
('login: a second worker takes the connection of the drag','Sftp/SessionOpener.cs','!_madeFor.ContainsKey(l) || !has)','!_madeFor.ContainsKey(l) || true)','*OneTimeCodeTests'),
('login: dragged files wait for the queue','App/Models/MainModel.DragOut.cs','opener.OpenForDragAsync','opener.OpenAsync','*LoginQuestionTests'),
# What a server says without a question.
('says: nobody is told','Sftp/LoginConversation.cs','            Hear($"{title}','            if (title == "?") Hear($"{title}','*OneTimeCodeTests'),
('says: no time for the page','Sftp/LoginConversation.cs','if (page || mayWait) waiting(false);','if (mayWait) waiting(false);','*OneTimeCodeTests'),
('says: waits although nobody sees it','Sftp/LoginConversation.cs','settings.ServerSays?.Invoke(text) != true)','settings.ServerSays?.Invoke(text) is null)','*OneTimeCodeTests'),
('says: holds the login for ever','Sftp/LoginConversation.cs','++_texts > MaxTexts','++_texts > 999','*OneTimeCodeTests'),
('says: hidden characters shown','Sftp/LoginConversation.cs','text = LoginQuestion.Clean(text, 1000, 12);','text = text.Trim();','*OneTimeCodeTests'),
('says: each session needs the page again',S,'talk.Asked || talk.NeededPage','talk.Asked','*OneTimeCodeTests'),
('says: not shown while connecting','App/Models/MainModel.cs','ServerSays = Listen(), ','','*LoginQuestionTests'),
('says: text stays after the login','App/Models/MainModel.Connecting.cs','        ServerText = null;\n','','*LoginQuestionTests'),
('says: window does not show it','App/Views/PaneView.xaml.cs','ServerSays.Visibility = said.Length > 0 ?','ServerSays.Visibility = said.Length < 0 ?','*LoginQuestionTests'),
('says: Esc does nothing in the text','App/Views/PaneView.xaml.cs','if (e.Key == Key.Escape) { e.Handled','if (e.Key == Key.F24) { e.Handled','*LoginQuestionTests'),
('says: unreadable text ends the login',S,'if (listen && !talk.Asked && IsUnreadableText(e)) return false;','','*OneTimeCodeTests'),
('says: text before the login not heard',S,'listen ? c => talk.Hear(c.Message, mayWait: false) : null','null','*OneTimeCodeTests'),
]
os.environ['MACSCP_PATIENCE'] = '40'   # Below the time limit of the test program, so that a wait in vain names its test.
slots = queue.Queue(); writing = threading.Lock()
def prepare(n):
    slot = os.path.join(work, f'slot{n}')
    for part in ('platform/windows', 'shared'):
        for folder, names, files in os.walk(os.path.join(repo, part)):
            names[:] = [x for x in names if x not in ('bin', 'obj', 'artifacts')]
            to = os.path.join(slot, os.path.relpath(folder, repo)); os.makedirs(to, exist_ok=True)
            for x in os.listdir(to):   # A test that is gone from the sources would still run.
                if x not in names + files + ['bin', 'obj', 'artifacts']: discard(os.path.join(to, x))
            for x in files: copy(os.path.join(folder, x), os.path.join(to, x))
    slots.put(slot)
def discard(path):
    """Only below the copies, and links are not followed."""
    if not os.path.realpath(path).startswith(os.path.realpath(work) + os.sep): raise RuntimeError(path + ' is not in the copies')
    if os.path.isdir(path): shutil.rmtree(path)
    else: os.remove(path)
def copy(a, b):
    data = open(a, 'rb').read()
    if not os.path.exists(b) or open(b, 'rb').read() != data: open(b, 'wb').write(data)
def failures(tests, limit=210):
    p = subprocess.Popen(tests, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, encoding='utf-8', errors='replace')
    try: out = p.communicate(timeout=limit)[0]
    except subprocess.TimeoutExpired:   # A window that waits for an answer can outlive the time limit of the test program.
        subprocess.run(['taskkill', '/T', '/F', '/PID', str(p.pid)], capture_output=True)
        out = p.communicate()[0]; p.returncode = 3
    # A test that failed says more than another one that never ended after it.
    failed = set(re.findall(r'^failed MacSCP\.(?:Core|App)\.Tests\.(\S+?)(?:\(| \()', out, re.M))
    if failed or p.returncode in (0, 2, 8): return failed, p.returncode
    return {'the tests hang' if p.returncode == 3 else 'the tests crash'}, p.returncode
noticed = {'MacSCP.App.Tests': set(), 'MacSCP.Core.Tests': set()}
def sound(suite):
    """The tests that failed without any defect."""
    if not noticed[suite]: return set()
    slot = slots.get(); slots.put(slot)   # Nothing else runs any more.
    t = os.path.join(slot, 'platform', 'windows', 'tests', suite)
    b = subprocess.run(['dotnet', 'build', t, '-v', 'quiet', '-nologo', '-p:TreatWarningsAsErrors=false', '--disable-build-servers'], capture_output=True, text=True)
    if b.returncode: return {'does not build'}
    os.environ['MACSCP_PATIENCE'] = '120'
    exe = [os.path.join(t, 'bin', 'Debug', 'net11.0-windows', *(['win-x64'] if 'App' in suite else []), suite + '.exe'), '--timeout', '5m', '--progress', 'off', '--parallel', 'all']
    exe += ['--filter-method', *('*.' + x for x in noticed[suite])]
    failed = failures(exe, 330)[0]
    return failed and failures(exe, 330)[0] & failed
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
            exe = [os.path.join(t, 'bin', 'Debug', 'net11.0-windows', *(['win-x64'] if app else []), suite + '.exe'), '--timeout', '3m', '--progress', 'off', '--parallel', 'all']
            failed = set()
            for tests in ([['--filter-method', '*.' + known[name]]] if name in known else []) + [['--filter-class', flt]]:
                failed, code = failures(exe + ['--stop-on-fail', 'on'] + tests)
                if failed: failed &= failures(exe + (tests if failed & {'the tests hang', 'the tests crash'} else ['--filter-method', *('*.' + x for x in failed)]))[0]
                if failed: break
            if failed and not failed & {'the tests hang', 'the tests crash'}:
                with writing:   # At once, so that a run that is stopped was not for nothing.
                    known[name] = sorted(failed)[0]
                    with open(memory, 'w', encoding='utf-8') as f: json.dump(known, f, indent=0)
        finally: open(p, 'wb').write(original)
        with writing: noticed[suite] |= failed - {'the tests hang', 'the tests crash'}
        return f'noticed   {name}: {len(failed)} ({", ".join(sorted(failed)[:3])})' if failed else f'NOT NOTICED {name} (exit {code})'
    finally: slots.put(slot)
if sys.argv[1:] == ['--check']:
    def places(m):
        path = os.path.join(here, 'src/MacSCP.App/' + m[1][4:] if m[1].startswith('App/') else C + m[1])
        return open(path, encoding='utf-8').read().count(m[2])
    stale = [f'{m[0]}: {places(m)} matches' for m in M if places(m) != 1]
    print('\n'.join(stale) or f'All {len(M)} defects match one place.')
    sys.exit(1 if stale else 0)
os.makedirs(work, exist_ok=True)
lock = open(os.path.join(work, 'lock'), 'w')
try: msvcrt.locking(lock.fileno(), msvcrt.LK_NBLCK, 1)
except OSError: sys.exit('Another run is at work in the same copies.')
with open(os.path.join(work, 'pid'), 'w') as f: f.write(str(os.getpid()))   # To stop this run and no other.
only = sys.argv[1:]
memory = os.path.join(work, 'noticed.json')
known = json.load(open(memory, encoding='utf-8')) if os.path.exists(memory) else {}
todo = [m for m in M if not only or any(o in m[0] for o in only)]
bad = 0
copies = min(5, max(1, len(todo)))
with ThreadPoolExecutor(copies) as ex:
    list(ex.map(prepare, range(copies)))
    for line in ex.map(run, todo):
        bad += not line.startswith('noticed'); print(line, flush=True)
print(f'{len(todo) - bad} of {len(todo)} defects noticed')
wrong = set().union(*map(sound, noticed))
if wrong: print('PROVES NOTHING: without a defect these fail too: ' + ', '.join(sorted(wrong)))
sys.exit(bad > 0 or bool(wrong))
