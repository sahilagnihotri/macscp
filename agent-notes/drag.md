# W-drag-out: files of the server dragged to Explorer

## How
* Virtual files: `FileGroupDescriptorW`, `FileContents` as a stream, `IDataObjectAsyncCapability`. No shell extension, nothing to install.
* WPF's own `DoDragDrop` wraps the data and hides the asynchronous interface, so `ole32` is called directly.
* The object is handed out from a worker thread. Otherwise Explorer's calls would arrive on the UI thread and the window would stand still while a stream waits for the server.

## Found
* When the tree cannot be read (`GetData` of the descriptor fails), the shell shows nothing. Only the error bar of our pane says why. An error inside a file does give the error window of the shell.
* The shell writes the mark of the web when the format `ZoneIdentifier` is offered (seen on the copied files). W-motw should come to the same answer for downloads of the queue.
* On the hidden desktop of the tests no mouse message ever arrives, so `DoDragDrop` waits for ever. The test sets the button for its own thread and posts moves and the release to the window that has the capture.
* A pane marks the folder under the mouse on `DragOver`, not on `DragEnter`. When a drop follows without any `DragOver`, the files go to the open folder and not to the one under the mouse. Seen only with made up messages. It was so before this work.
* Under load falsify.py called two defects NOT NOTICED with exit 3: the first run reached its time limit, the second failed for the right reason, and the two answers have nothing in common. Run alone, both were noticed.

## Open
* A copy that Explorer is making is not in the list of transfers. `ConfirmLeaving` does not know about it, so closing the app ends it without a question. Disconnecting the tab does not stop it.
* After a login with a one time code the copy uses the connection of the tab. If that breaks during a copy, the user is asked for a new code. Not tested.
* Paths over 259 characters are left out with a message, because a file descriptor holds no more.
* Not tested: a real mouse, and Explorer as a process of its own. The tests use the drop target of the shell inside the test process, and COM calls between threads. Files over 4 GB were read at their end and their size was checked, but none was copied whole.

# W-drag-close: leaving during such a copy

* Closing the app, closing the tab and "Disconnect" now ask while a dragged copy runs, and so does an upgrade (`MainModel.MustAsk`). This replaces the first open point above.
* A copy counts from the first request until Explorer says it has ended, or two minutes after the last request. So after a crash of Explorer the question can still appear for two minutes, and a copy that has waited longer than that for an answer in Explorer's own window is ended without a question.
* After leaving, `OfferedFiles.EndAsync` holds for good: a later read gets an error and never logs in again. A login under way for the copy is stopped too, with its question for a code.
* The question when quitting was tested on the model, not by closing the real window during a copy.
