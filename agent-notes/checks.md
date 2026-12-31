# Notes of the worker "checks"

## S1 and S2: origin of the archives in platform/osx/Vendor (2026-12-31)
- Result: both archives come from the authors. `platform/osx/scripts/deps/check-origin.py --falsify` repeats the check. It passed with fresh downloads, and 11 changed copies were refused, 2 unchanged ones accepted.
- libssh2-1.11.1.tar.gz: byte for byte the published file. Good signature of Daniel Stenberg, 27EDEAF22F3ABCEB50DB9A125CC908FDB71E12C2, confirmed at daniel.haxx.se/address.html and curl.se/docs/verify.html. The same key also comes from keys.openpgp.org.
- openssl-3.5.10: the release has the published sha256 (809c7302...) and a good signature of OpenSSL, B146647E45A7B33947AB226B2A2C87D161692D40, confirmed at openssl-library.org/source and in doc/fingerprints.txt of the source.
- The trimmed archive: 2526 files, all identical to the release in content and executable bit. 3259 files left out, all in test/, fuzz/, demos/, doc/.
- Two things the old description did not say: all 24 `build.info` files of those four folders are still there, and `tar` on the Mac added 2726 files `._NAME`, all the same 163 bytes with only com.apple.provenance. Both are harmless. The archive was not replaced. The descriptions in SHA256SUMS and ARCHITECTURE.md are corrected.
- Three headers in Sources/CSSH/include are the published ones.
- Open: the script was run on Windows only, not on a Mac or Linux. S3 (the same check in CI) stays open, the script is ready for it.

## W-upgrade-busy: an upgrade during a transfer (2026-12-31)
- Defect, seen in a real installation: a setup asked the app to close, the app ended without waiting for an answer, and the upload was cut at 10.6 of 60 MB. WPF closes every window as soon as one has agreed to the end of the session, and ignores a cancelled `Closing`.
- Now `App.OnSessionEnding` refuses while a transfer is unfinished or a file is open in an editor, and shows the normal question. A silent upgrade stops with exit code 5, a visible one waits with "Try again". Signing out of Windows takes the same way, but was not tried for real.
- Checked with the real installer: after "Cancel" the upload completes in the old version. After "Quit" the part file stays, the upgrade succeeds, and the same transfer completes in the new version.
- Tests: `EndingTests`, the stage "Upgrading during a transfer" in `test-installer.ps1`, and one more broken installer in `-Falsify` (11 installers, all judged correctly). Four defects for `EndingTests` were all noticed.
- Not tried: "Ignore the error and continue" in the visible setup.
- Pictures of windows on the hidden desktop come out blank, also of windows this change does not touch. The question was therefore worked by UI Automation, but not seen in a picture.

## W-installer-seen: the wizard on Windows 11 (2026-12-31)
- Every page was looked at in pictures of the setup window: folder, desktop icon, ready, installing, end page with "Launch MacSCP". Names, texts and icon are right, the desktop icon points to the program, the app starts. The removal refuses while the app runs, then leaves nothing.
- Changed: the removal said that everything goes. It now says that settings, sites and passwords stay.
- `installer.ps1 -Timestamp` works. The setup, MacSCP.exe, MacSCP.dll and MacSCP.Core.dll carry a DigiCert timestamp. That setup was a trial in `artifacts/own/checks` and is gone, the standard output folder was not touched.
- SmartScreen: open. A copy marked as downloaded (ZoneId=3) was made but not started, because Windows then asks Microsoft about the file. So the warning in README.md is still not confirmed by sight.
- Open: Windows 10. The picture in the wizard is the plain box of Inno Setup, only a matter of looks.
