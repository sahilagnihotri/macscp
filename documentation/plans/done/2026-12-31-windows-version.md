# MacSCP for Windows plan

> **Status:** DONE (2026-12-31). Not covered: the Mac suite still has to run on a Mac (TODO.md, W1-mac-verify).

Design: `docs/superpowers/specs/2026-12-31-windows-version-design.md`. One item is at least one commit on master.

- W1 Folder split: `platform/osx`, `platform/windows`, `shared/test-server`. Check the Swift manifest, file
  parsing and paths in a Linux container, because no Mac is available. The Mac suite must be rerun on a Mac.
- W2 `Core/Sftp`: session, authentication, host keys, file operations, upload and download with resume.
- W3 `Core/Files` and `Core/Transfers`: sources, Windows name rules, delete guard, queue.
- W4 `Core/Sites`: store, Credential Manager, ssh_config import.
- W5 `App`: main window, panes, login, host key prompt, conflict prompt, queue, properties, keys, drag and drop.
- W6 Falsify the safety tests, measure coverage, security review.
- W7 `scripts/`: build, test, publish, certificate, installer. Verify a real install, start and uninstall.

Destructive tests reach only the container, a temporary folder or a recorder.
