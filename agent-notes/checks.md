# checks, third round

## W-falsify-hang
- Measured with the old tests and five minutes for each of the eleven defects: some named a test when they had the time, the others hung or crashed. Causes: fixed waits of 60 to 240 seconds, a queue whose connection did not listen to its cancellation, a blocked UI thread, a dialog that nobody answers, an error on the UI thread that ended the process, and `falsify.py` dropped the names of failed tests when another test never ended.
- With the changes all eleven are noticed by named tests, 10 min 8 s for the eleven, and the control run without defects was clean.
- Afterwards on the newest code, without defects, debug: WindowTests, ServerWindowTests, CancelConnectingTests, TransfersTests and EditSyncTests, 68 passed, 0 skipped. Not run: the whole list of defects, the whole suite, release.
- `MainTests.A_folder_directly_below_the_root_goes_only_after_its_full_path_was_shown` failed once with "Sequence contains no matching element", and on unchanged HEAD too, while the server on port 2224 was being changed.

## W-drag-check
- Done by checks-2. A second test of mine with a drop target in another process also passed, with 20 MB and with 4,400,000,000 bytes (76 s, same length and SHA-256). Not committed, because it is the same test.
