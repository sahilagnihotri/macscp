# reviewer

## 2026-12-31 Fixes in the app after the adversarial review

Each test below was seen to fail without its fix and to pass with it. App suite at 30644ba: 88 passed, 0 failed, 0 skipped, Debug
only. The core of that commit was in the build.

| Finding | Commit | Test |
|---|---|---|
| 1 click takes the wrong row | 0b18129 | `A_click_takes_the_row_under_the_mouse_and_scrolls_nothing` |
| 4 refresh with a large selection | e8203ec | `A_refresh_counts_a_large_selection_once` |
| 15 late folder in a disconnected pane | 2041194 | `An_answer_that_comes_after_the_end_of_the_connection_shows_nothing` |
| 14 disconnect while connecting | cd3fe36 | `A_disconnect_ends_a_connection_that_is_still_being_made` |
| 20 paused transfers | 0b29c84 | `Leaving_with_a_paused_transfer_asks_first_but_not_with_a_failed_one` |
| 21 row with the cursor | 051a317 | `Commands_act_on_the_row_with_the_cursor_when_none_is_selected` |
| 18 screen readers | 04f656f | three tests named `A_screen_reader_hears_...` |
| 25 contrast theme | 30644ba | `Every_theme_has_every_colour_and_text_can_be_read`, `Selected_rows_and_the_active_bar_stand_out_with_a_contrast_theme` |

Learned:
- Refresh with 20,000 selected files: 92.7 s before, 0.3 to 0.5 s after (24 refreshes at about 20,000 files). In three earlier runs with
  several sizes in one process, one selection of 20,000 took 2.6 to 4.2 s. The cause was not found, and later runs did not show it.
- 25 hid a defect: with a contrast theme a selected row looked like any other, because paper and selection had the same colour.
- WPF raises no LiveRegionChanged by itself. `Announcer.cs` does it. `Dialogs.cs` sets LiveSetting too and does not call it yet.
- `RaiseEvent(Click)` does not close a dialog through an IsCancel button. Close the window in tests.

Not verified: a physical mouse, Narrator or NVDA, Windows with a contrast theme really switched on, the release build.
