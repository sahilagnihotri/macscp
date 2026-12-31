/* A PAM module for tests only: asks what its arguments say and compares the answers.
   for=USER,USER whom to ask, a "*" at the end stands for any more letters. The others are let through to the next line.
   ask=TEXT prompt, with "_" for a space. echo shows the answer while it is typed. want=TEXT the right answer. or=TEXT another one.
   once accepts it one time only, until the file /run/used-USER is removed. say=TEXT a line before the question.
   wait=N seconds between the right answer and the login, like a confirmation on a phone. rude: the texts a hostile server could send. */
#include <security/pam_modules.h>
#include <security/pam_ext.h>
#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>

static char *text(const char *from) { char *t = strdup(from); for (char *c = t; *c; c++) if (*c == '_') *c = ' '; return t; }

int pam_sm_authenticate(pam_handle_t *h, int flags, int argc, const char **argv) {
    char *ask = "Code: ", *want = "", *or = 0, *say = 0, *got = 0; int style = PAM_PROMPT_ECHO_OFF, once = 0, wait = 0;
    const char *user = ""; pam_get_user(h, &user, 0);
    for (int i = 0; i < argc; i++) {
        if (!strncmp(argv[i], "for=", 4)) {
            char *names = strdup(argv[i] + 4), *n = strtok(names, ",");
            while (n && (n[strlen(n) - 1] == '*' ? strncmp(n, user, strlen(n) - 1) : strcmp(n, user))) n = strtok(0, ",");
            if (!n) return PAM_IGNORE;
        }
        else if (!strncmp(argv[i], "ask=", 4)) ask = text(argv[i] + 4);
        else if (!strncmp(argv[i], "want=", 5)) want = text(argv[i] + 5);
        else if (!strncmp(argv[i], "or=", 3)) or = text(argv[i] + 3);
        else if (!strncmp(argv[i], "say=", 4)) say = text(argv[i] + 4);
        else if (!strncmp(argv[i], "wait=", 5)) wait = atoi(argv[i] + 5);
        else if (!strcmp(argv[i], "echo")) style = PAM_PROMPT_ECHO_ON;
        else if (!strcmp(argv[i], "once")) once = 1;
        else if (!strcmp(argv[i], "rude")) {
            say = malloc(5001); memset(say, 'x', 5000); say[5000] = 0;
            ask = "Code\033[2J \xe2\x80\xaereversed\xe2\x80\xac: ";
        }
    }
    if (say) pam_prompt(h, PAM_TEXT_INFO, 0, "%s", say);
    if (pam_prompt(h, style, &got, "%s", ask) != PAM_SUCCESS || !got || (strcmp(got, want) && (!or || strcmp(got, or)))) return PAM_AUTH_ERR;
    if (once) {
        char path[200]; snprintf(path, sizeof path, "/run/used-%s", user);
        int f = open(path, O_CREAT | O_EXCL | O_WRONLY, 0600); if (f < 0) return PAM_AUTH_ERR;
        close(f);
    }
    if (wait) sleep(wait);
    return PAM_SUCCESS;
}
int pam_sm_setcred(pam_handle_t *h, int flags, int argc, const char **argv) { return PAM_SUCCESS; }
