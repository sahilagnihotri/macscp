FROM alpine:3.20
RUN apk add --no-cache openssh-server openssh-sftp-server \
 && ssh-keygen -A \
 && adduser -D -s /bin/sh tester \
 && echo 'tester:testpass' | chpasswd \
 && mkdir -p /home/tester/.ssh /home/tester/data \
 && chmod 700 /home/tester/.ssh \
 && chown -R tester:tester /home/tester \
 && sed -i 's/^#\?PasswordAuthentication.*/PasswordAuthentication yes/' /etc/ssh/sshd_config \
 && echo 'Subsystem sftp internal-sftp' >> /etc/ssh/sshd_config \
 && echo 'MaxStartups 200' >> /etc/ssh/sshd_config \
 && adduser -D -s /bin/sh limited \
 && echo 'limited:testpass' | chpasswd \
 && printf 'Match User limited\n  ForceCommand internal-sftp -P setstat,fsetstat\n' >> /etc/ssh/sshd_config
COPY authorized_keys /home/tester/.ssh/authorized_keys
RUN chown tester:tester /home/tester/.ssh/authorized_keys && chmod 600 /home/tester/.ssh/authorized_keys
EXPOSE 22
CMD ["/usr/sbin/sshd", "-D", "-e"]
