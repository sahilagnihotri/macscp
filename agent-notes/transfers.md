# transfers, third round

## W-link-target-all
- "The same for the rest" is kept apart for files and for links. Cancel counts for both.
- Found on the way: an agreed file was known by size and time only, so a link with the same size and time in its place was replaced without a question. Now the kind counts too, at the question and just before the replacing.
- `touch -d 2020-01-01` in the test container (busybox) keeps the time of day of now. Two calls can differ by a second. Write the time out: `'2020-01-01 00:00:00'`.

## W-picked-links
- A picked link is looked up when it is picked, and the transfer gets the real path. So the rest of the transfer follows nothing, and the kept list needs no new field.
- The list of transfers shows the name of the target. The copy has the name of the link.
- The name of the link has to be checked as well: a link `a\b` to a file `b` would otherwise pass the check, which looks at the name of the source, and land in another folder.
- "Replace" for a folder onto a link removes the link and makes a folder. Nothing is written through it, whatever the answer.
- Links dragged to Explorer are still left out (OfferedFiles.cs, not part of this item).
- `MainTests.A_folder_directly_below_the_root_goes_only_after_its_full_path_was_shown` fails at a9aacdd without these changes too.

## W-recheck-test
- The swap cannot be timed from outside, so the queue has `Listed`, a call for tests between the reading of a folder and the check after it.
- Without the check, the names of the other folder got into the queue (57 tests of QueueTests passed with it, 0 skipped).

## W-part-orphans-old
- Two older names exist: `<name>.<12 hex>.macscp-part` and `<name>.macscp-part`. The finished transfer names those beside its target, once for each queue, three at most and then how many more. Nothing is deleted.
- Long names were cut for part names, so the name is made again with the id that was found and compared.
- A first test had `...AB` and `...ab` in one folder. On Windows that is one file, so the second write went into the first.
- The folder is read once for each queue. An old part file that appears later is not named.

## Gap found by the review of a0ac539
- A plain download of a folder never compared the real path, so a folder above a picked target that was swapped for a link was followed. Files were checked. Now a folder is checked too whenever it is known where it was, and so is everything below it.
- When the target itself becomes a link, it was refused before as well. So the test has to swap a folder above it.
- Old paused downloads in the kept list without that folder go on as before, without the check.

## Replace for a link to a folder on this PC
- It failed with "already exists". Now only the link is removed, after all bytes have arrived and after the last look, and only when it is still a link. What it leads to stays. A link that leads nowhere works too.
- A drive that is mounted in a folder is refused as before. Not tried with a real mount: `mklink` takes no drive that does not exist, and a real one is not to be mounted for a test.
