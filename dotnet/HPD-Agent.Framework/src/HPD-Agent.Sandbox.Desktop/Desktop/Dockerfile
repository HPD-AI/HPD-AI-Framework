# A headless accessible Linux desktop for the computer harness, run as an HPD Environment
# sandbox unit (Docker Containers). Nothing here starts on its own: the unit's services run
# `hpd-desktop <part>` and gate on `hpd-desktop ready <part>` (see SandboxDesktop.cs), and the
# harness starts hpd-computer-helper as a sidecar and speaks to it over stdin/stdout.
#
# Build with build-image.sh, which puts the Native AOT helper in the context:
#   desktop   the desktop and the helper
#   smoke     desktop + GTK 3 and the live-smoke fixture

FROM ubuntu:24.04@sha256:b70dd3c4c01054b2d52f59986b17a9b070612a0a8eee1bc8a8dde885bd120e18 AS desktop
RUN apt-get update \
 && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
      xvfb xauth x11-utils x11-xkb-utils xkb-data \
      dbus dbus-x11 at-spi2-core \
      openbox \
      libx11-6 libxdamage1 libxres1 libxtst6 fonts-dejavu-core \
 && rm -rf /var/lib/apt/lists/*
# The base image's uid 1000 account is replaced by the agent account.
RUN if id ubuntu >/dev/null 2>&1; then userdel --remove ubuntu; fi
RUN useradd --uid 1000 --create-home --home-dir /home/agent --shell /bin/sh agent
COPY hpd-desktop /opt/hpd/bin/hpd-desktop
COPY hpd-computer-helper /opt/hpd/bin/hpd-computer-helper
ENV DISPLAY=:99 \
    HOME=/home/agent \
    XDG_RUNTIME_DIR=/tmp/xdg \
    DBUS_SESSION_BUS_ADDRESS=unix:path=/tmp/xdg/bus \
    NO_AT_BRIDGE=0 \
    GTK_MODULES=gail:atk-bridge \
    PATH=/opt/hpd/bin:/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin
USER 1000:1000
WORKDIR /home/agent

FROM desktop AS smoke
USER root
RUN apt-get update \
 && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends python3-gi gir1.2-gtk-3.0 librsvg2-common \
 && rm -rf /var/lib/apt/lists/*
COPY gtk_fixture.py /opt/hpd/fixture/gtk_fixture.py
USER 1000:1000
