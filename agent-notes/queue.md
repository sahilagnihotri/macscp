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
