# A throwaway "VPS": Debian with systemd and Docker, so the real installer, sockets and units are what gets tested.
FROM docker:29-dind AS docker
FROM debian:bookworm-slim
# Behind an intercepting proxy, put its certificate next to this file as ca.crt.
COPY ca* /usr/local/share/ca-certificates/
RUN if [ -s /usr/local/share/ca-certificates/ca.crt ]; then sed -i 's|http://|https://|' /etc/apt/sources.list.d/*; echo 'Acquire::https::CaInfo "/usr/local/share/ca-certificates/ca.crt";' > /etc/apt/apt.conf.d/99ca; fi \
 && apt-get update -qq \
 && apt-get install -y -qq --no-install-recommends systemd systemd-sysv dbus iptables iproute2 git curl ca-certificates procps openssl >/dev/null \
 && rm -rf /var/lib/apt/lists/* /lib/systemd/system/multi-user.target.wants/getty.target
COPY --from=docker /usr/local/bin/ /usr/local/bin/
COPY --from=docker /usr/local/libexec/docker /usr/local/libexec/docker
COPY daemon.json /etc/docker/daemon.json
COPY docker.service /etc/systemd/system/docker.service
RUN systemctl enable docker 2>/dev/null
VOLUME /var/lib/docker
STOPSIGNAL SIGRTMIN+3
CMD ["/sbin/init"]
