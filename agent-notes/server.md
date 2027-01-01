# server, third round

## W-bad-utf8
- Measured with Tmds.Ssh 0.91.0 and read in its source (commit 1cecffd): the list turns each byte that is no UTF-8 into U+FFFD (`SftpFileEntry.FileName`), and every request writes its path as strict UTF-8 (`ProtocolEncoding.UTF8`). The raw bytes are internal (`NameBytes`) and there is no option for the encoding. So the library cannot name such a file. It stays out of reach.
- Worse than known: with the files `a\377` and `a\357\277\275` in one folder, a request for the first one reached the second. Delete, rename, rights and download would have taken the wrong file. Now no request is made with such a name, and the message says why and what to do.
- A link to such a name, and half a surrogate pair in a name of this PC, gave an exception of the library that nothing handled. Now they give the same message.
- A folder that holds such a name is refused before anything directly in it is deleted. Folders beside it that were deleted earlier in the same tree are gone.
- A file whose real name contains U+FFFD is refused too, because it cannot be told from the others.
