# checks-2, third round

## W-drag-check
- Drop target in a second process: the test program starts itself once more as a window under the pointer with the drop target of the shell. A drag from the real window gives it the whole tree, and the window stays usable (`DragOutProcessTests`). Not tried: the real Explorer and a real mouse.
- A file of 4,299,967,419 bytes went through whole: all bytes compared, with words on both sides of 2 and 4 GB. 107 s in debug, 239 s in release, 3 min 52 s on a busier PC. It needs 4.3 GB in the temporary folder, so it is not a standard test: `scripts/check-large-drag.ps1`.
- Seen failing by hand in a copy: the position of a read cut to 32 bits (other contents), the high half of the size left out (5,000,123 bytes arrive).

### Open: the mark of the web reaches only the first dragged item
- The shell asks for `ZoneIdentifier` once and marks only the first item of the list. Measured in process with the same files in three orders: `big.bin` first, only `big.bin` is marked. `none` first, only `none`. The folder `sub` first, nothing at all.
- The window lists folders first, so a drag that contains a folder leaves every file without the mark. README ("Mark every download as coming from the internet") is not true for such a drag.
- Our object is not at fault: a target in the second process that passes the calls on gets zone 3. `The_shell_copies_a_tree_into_a_folder` does not show it, because it offers `big.bin` first and looks only at that file.
- No fix was tried. The code belongs to `window`, who was told.

### Small
- `MainModel.IsCopyingOut` is false for a moment after the drop, until the other program asks for the list. Closing the window in that moment asks nothing.
