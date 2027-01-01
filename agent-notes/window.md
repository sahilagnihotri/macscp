# Worker "window": what was measured

## W-kept-limits
- The list (file format 2) has a date for each transfer. A login that only looks at it does not change the date. Lists of format 1 take the date of their file.
- 50,001 transfers in the queue: the question on leaving names the limit and the rest. The list that is written holds the first 50,000 and the number of the others.
- A last save that fails is told after the sessions have ended. With the real window: the message stayed open for more than 9 seconds, longer than the 8 seconds the window waits for its sessions.
- Lists of a server that nobody logs in to again stay on the disk, because there is nobody to tell.
