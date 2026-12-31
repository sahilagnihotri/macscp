# Notes of the worker "queue"

## W-queue-speed (2026-12-31)
- Measured on a busy PC, release build, two workers, uploads of files that do not exist and sessions that never connect, so that only the queue costs something. In milliseconds, before and after:

| Jobs | Run all | Add and pause each | Cancel each | Start again and pause each | Remove each |
|---|---|---|---|---|---|
| 2,500 | 2301, 2139 | 246, 21 | 244, 2 | 154, 56 | 67, 1 |
| 5,000 | 4827, 3490 | 754, 40 | 827, 13 | 1023, 24 | 245, 1 |
| 20,000 | 37346, 8062 | 80614, 165 | 74275, 28 | 81965, 279 | 9627, 13 |

- What is left of "Run all" is about 0.4 ms for each job, and does not grow with the list.
- Clearing the finished rows of a list with 10,000 rows took the window 665 ms, now 46 ms. The summary is counted as the news comes in.
- The benchmark was not kept. The test `The_work_for_one_job_does_not_grow_with_the_list` counts what the workers look at.
- Both programs ran in debug and release. Core: 410 passed in each. App: 144 passed, and the two end to end tests ran out of time at 100% CPU in the full runs. Alone they passed in debug and in release.

## W-link-target (2026-12-31)
- The question about a taken name says when a link is in the way. Known for both directions.
- "Do the same for the rest", answered with Replace for a plain file, still replaces later links without saying so.
- On this PC, "Replace" for a link to a folder fails with "already exists" after the question. Nothing is changed.

## W-part-orphans (2026-12-31)
- The id in the name of a part file now has two halves: 12 characters for who, where and which file, and 8 for the version of the source. When a new version has arrived, part files with the same first half and another second half are removed. A new version that fails or is cancelled leaves them.
- The id also holds the name of the PC now. Two PCs that upload the same path do not touch each other's part files.
- Part files of an older version of the app have another name. They are not continued and not removed.
- Removed on the PC: only a plain file with one link that no program has open, deleted by its handle.
- Removed on the server: only a private file of the same user that did not change for 2 minutes by the clock of the server. SFTP cannot say whether a file is open, and it cannot delete by handle, so a very short moment between the check and the delete remains.
- Each target folder is read once per run of the app, not once per file.
- The test `Pause_keeps_the_part_resume_continues_cancel_and_retry_work` left out starts at 0 bytes, so a restart from zero could pass. It counts them now, and the defect "never resumes" is noticed.
- Full runs: Core 472 of 472 in debug and 483 of 483 in release, App 155 of 155 and 166 of 166. No skips.

## W-motw (2027-01-01)
- Every download gets the mark of the web, zone 3 and nothing about the server. It is written on the part file before the first byte, so the finished file never exists without it. A continued part file is marked too.
- Files opened for editing had the mark already (`EditFolder.MarkAsForeign`), and files dragged to Explorer get it from the shell. So all ways out of the server agree, and there is no exception for editing.
- Checked with Windows PowerShell: it lists the stream `Zone.Identifier`, and Windows says the zone is Internet.
- A mark that cannot be written is left out without a message. Tested with a stream that another program holds, not with a real FAT disk or network drive.
- Not tested: the SmartScreen window itself.
- Core 492 of 492 and App 172 of 172, in debug and in release. No skips. All 5 new defects are noticed.

## W-queue-kept (2027-01-01)
- Transfers that are waiting, running, paused or failed are kept in `transfers\` of the profile, one file per queue. After the next login with the same host, port and user they are in the list, paused. There is no question at the login, and nothing starts by itself.
- The list holds server, user and paths. No password.
- Closing the app does not ask about transfers of an earlier run that nobody touched. Those that the user paused in this run still cause the question.
- Answers are not kept, neither "do the same for the rest" nor "Replace". It asks again.
- When the app is ended by force, up to about a second of changes is missing. A finished file can then be in the list again: it asks because the name is taken, or a move says that the original is gone. If that second falls into the moment of replacing a file, the rights of the old file can be lost.
- Uploads of files open in an editor are not kept. `EditFolder` looks after them.
- There is no limit for size or age: a server that is never used again keeps its list.
- If the last save at the end fails, nobody is told.
- A damaged list is renamed to `.damaged` with a message. One from a newer version is left alone.

## W-offline-test (2027-01-01)
- Found by reading, not by running: "send again" was lost when the running try failed afterwards, or had failed already without being seen. One save during a pause could also start two tries. The worker for edits had fixes and tests for both in the tree, so I changed nothing.
- Whether this caused the one failed test is not proven.

- The window test `A_click_takes_the_row_under_the_mouse_and_scrolls_nothing` failed once in a full debug run, in its preparation: the list had not scrolled yet after `ScrollIntoView` and one `Pump`. Alone the class passes. The cause is not proven. Waiting for the offset instead of pumping once should make it steady.
