# server, third round

## W-bad-utf8
- Measured with Tmds.Ssh 0.91.0 and read in its source (commit 1cecffd): the list turns each byte that is no UTF-8 into U+FFFD (`SftpFileEntry.FileName`), and every request writes its path as strict UTF-8 (`ProtocolEncoding.UTF8`). The raw bytes are internal (`NameBytes`) and there is no option for the encoding. So the library cannot name such a file. It stays out of reach.
- Worse than known: with the files `a\377` and `a\357\277\275` in one folder, a request for the first one reached the second. Delete, rename, rights and download would have taken the wrong file. Now no request is made with such a name, and the message says why and what to do.
- A link to such a name, and half a surrogate pair in a name of this PC, gave an exception of the library that nothing handled. Now they give the same message.
- A folder that holds such a name is refused before anything directly in it is deleted. Folders beside it that were deleted earlier in the same tree are gone.
- A file whose real name contains U+FFFD is refused too, because it cannot be told from the others.

## W-otp-real
- The container has the real `pam_google_authenticator.so` (1.09, from Alpine 3.20) now. Each test makes a user with the program `google-authenticator` (`-t -d -f -C -q -r 3 -R 30 -w 3 -e 1`) and computes the code from the secret (RFC 6238), by the clock of the container.
- Passed without a change in the app: password and code, key and code, one code for two sessions, a used code refused and asked again, the code for a lost phone. With a wrong step of 31 seconds in the test both cases fail, so the module really checks.
- Not tried: a real Duo server and Windows OpenSSH.
- A condition with a jump in the PAM file (`success=1`) breaks `pam_setcred` of every user in OpenSSH 9.7. So the module stands in the chain with `nullok` and skips users without its file.

## W-delete-near-root
- On a server a folder directly below `/` can go when the login starts in `/` and the list of `/` has none of etc, usr, bin, var, proc and no drive (one capital letter, or `x:`, as some servers on Windows show them). A root that cannot be read keeps its folders. Tested with users in a jail of their own in the container (`OtpServer.NewJail`), never with a real root.
- OpenSSH wants the folder of a jail to belong to root. So an ordinary jailed user gets "permission denied" from the server for a folder directly below it, after its content was deleted. The rule helps on other servers, and for content the user may change.
- On this PC: a fixed disk, not the one of Windows, no system attribute, and a real path that equals the path (a drive made with `subst` or a mounted share is refused). The facts come through `LocalSource.Look`, which the tests replace. The app itself was never run against the top of a real drive.
- The question lists the full paths, at most 8. With more, none is named and each is refused with the reason.
- Synchronise still refuses such folders, because its question does not name the full path.
- 10 defects in the rules, 3 in the question, and the older ones of both guards were noticed. Also passed in release, because the real path comes from a native call.

## W-otp-sessions
- Reproduced with `MaxSessions 1`: the list had the first login, the queue the second. A drag to another program during a transfer got an error, and a transfer during a drag too.
- Now a drag and the queue each get a further login of their own. Whoever comes first uses what is free without a question. The second one asks the user a third time. A second worker of the queue, or a second drag, is refused without a question, as before.
- A connection that was lent to the other kind while it was free stays with it, and the new login takes its place.
- The limit of three logins in all (`MaxLogins`) is only a backstop: no test reaches it, because the rule of one login for each kind stops before it.
- Tested by the opener alone in both orders, and by the window model with a slow line, a running upload and a dragged file.
