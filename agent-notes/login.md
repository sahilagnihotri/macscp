# Notes of the worker "login": stopping a connection, and one time codes

## What the library can do (Tmds.Ssh 0.91.0, source of commit 1cecffd read, and tried against OpenSSH with PAM)

* `KeyboardInteractiveCredential` gives title, instruction and prompts with echo on or off, for several rounds and attempts.
* Partial success works: publickey and then keyboard-interactive or password, and password and then keyboard-interactive.
  The credentials are not told about it. Only the log event `PartialSuccessAuth` says so. `LoginConversation` listens for that name and to
  nothing else. After an update of the library, `OneTimeCodeTests.A_key_and_then_something_more` fails if the event was renamed.
* One `SshClient` carries several SFTP channels at the same time. The list and both workers of the queue were tried over one connection.
* Its own limit for connecting goes on where it stopped. After an answer that is too short for a confirmation on a phone, so `SftpSession` has its own.
* OpenSSH puts information of PAM into the text of the prompt. The last line is taken as the question, the rest as the instruction.

## Decisions

* Servers that ask nothing keep one connection for each session, as before. Sessions share one only after the user had to answer.
* The password is given once to a hidden question that is about a password. "One-time password", "PIN" and the like go to the user.
* Login with a key: questions are asked only after the server accepted the key. A refused key never leads to a question.
* A refused password alone still leads to the usual question for the password, which can save it.
* No in the question ends the login without a message. One no counts for both workers of the queue.
* Limits: 3 attempts, 10 questions, 2 minutes after an answer.

## Open

* W-otp-info: a server can send a round with text and no question, for example a web address to log in with. The library wants an
  answer at once, so the text is only shown together with the next question. Such a login by web address cannot be used.
* Only tried with the test modules of `shared/test-server/otp`, not with a real Duo, Google Authenticator or Windows OpenSSH server.
* `otp-server.sh` is in git without the executable bit, because a commit with paths on Windows drops it. On a Mac: `bash otp-server.sh`.

## Tests

* `scripts/test.ps1` starts the container `macscp-test-otp` (port 2223) when it is not up. `test-own.py` and `falsify.py` need it, but do not
  start it. It has to stay up while others test.
* A code counts one time, so each test makes its own user in the container. A shared user made runs at the same time disturb each other.
* On a PC at full load "review: cancel between remove and rename" went unnoticed twice and was noticed when it ran alone. Its test
  depends on timing.

## Follow-ups (2027-01-01)

* W-otp-saved, done (c2c877d). The test failed first: with a server that says only after the code that the password was wrong (user `late`), "wrong"
  was saved, also over an earlier saved one. Now nothing is saved when the server asked for a password in a question. The right password with a
  code after it is still saved. What the user typed in the question is not saved, because which one the server accepted is not known.
* W-otp-sessions, done. With `MaxSessions 1` every transfer failed: "opens no further session". Now the app asks for one more login, and all transfers
  go one after the other over that connection. It is kept, so later transfers do not ask again. There is no third login: whoever needs one gets
  "allows only one session for each login". Dragging out during a transfer can meet this. That case is not tested.
* A server frees a session a moment after it was closed, so a transfer started right then can wait for a retry (two seconds).
* To change the server while others test: `NAME=other PORT=2224 otp-server.sh start`, with MACSCP_TEST_OTP_CONTAINER and MACSCP_TEST_OTP_PORT for the tests.
