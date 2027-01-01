FROM alpine:3.20
RUN apk add --no-cache openssh-server-pam openssh-sftp-server linux-pam google-authenticator && apk add --no-cache --virtual build gcc musl-dev linux-pam-dev
COPY pam_ask.c /tmp/
RUN gcc -shared -fPIC -o /lib/security/pam_ask.so /tmp/pam_ask.c -lpam && apk del build && ssh-keygen -A
COPY sshd_config /etc/ssh/sshd_config
RUN printf 'To log in, open https://login.example.test/a1b2c3\n' > /etc/ssh/banner-web && printf 'Caf\351 only\n' > /etc/ssh/banner-bad
COPY authorized_keys /etc/ssh/test_keys
COPY sshd.pam /etc/pam.d/sshd
RUN for u in code late pin key keypass phone rude web badtext; do adduser -D -s /bin/sh $u && echo "$u:testpass" | chpasswd; done && chmod 644 /etc/ssh/test_keys
EXPOSE 22
CMD ["/usr/sbin/sshd.pam", "-D", "-e"]
