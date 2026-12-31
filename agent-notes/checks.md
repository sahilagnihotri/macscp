# Notes of the worker "checks"

## S1 and S2: origin of the archives in platform/osx/Vendor (2026-12-31)
- Result: both archives come from the authors. `platform/osx/scripts/deps/check-origin.py --falsify` repeats the check. It passed with fresh downloads, and 11 changed copies were refused, 2 unchanged ones accepted.
- libssh2-1.11.1.tar.gz: byte for byte the published file. Good signature of Daniel Stenberg, 27EDEAF22F3ABCEB50DB9A125CC908FDB71E12C2, confirmed at daniel.haxx.se/address.html and curl.se/docs/verify.html. The same key also comes from keys.openpgp.org.
- openssl-3.5.10: the release has the published sha256 (809c7302...) and a good signature of OpenSSL, B146647E45A7B33947AB226B2A2C87D161692D40, confirmed at openssl-library.org/source and in doc/fingerprints.txt of the source.
- The trimmed archive: 2526 files, all identical to the release in content and executable bit. 3259 files left out, all in test/, fuzz/, demos/, doc/.
- Two things the old description did not say: all 24 `build.info` files of those four folders are still there, and `tar` on the Mac added 2726 files `._NAME`, all the same 163 bytes with only com.apple.provenance. Both are harmless. The archive was not replaced. The descriptions in SHA256SUMS and ARCHITECTURE.md are corrected.
- Three headers in Sources/CSSH/include are the published ones.
- Open: the script was run on Windows only, not on a Mac or Linux. S3 (the same check in CI) stays open, the script is ready for it.
