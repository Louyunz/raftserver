FROM ubuntu:24.04

ENV DEBIAN_FRONTEND=noninteractive
ENV WINEPREFIX=/data/wineprefix
ENV WINEDEBUG=-all
ENV WINEDLLOVERRIDES="winhttp=n,b"
ENV RAFT_DEDICATED=1

RUN dpkg --add-architecture i386 && \
    apt-get update && \
    apt-get install -y --no-install-recommends \
      ca-certificates curl wget gnupg2 software-properties-common \
      wine64 wine32 winbind xvfb \
      dotnet-runtime-8.0 \
      lib32gcc-s1 && \
    rm -rf /var/lib/apt/lists/*

# Install SteamCMD (for downloading Raft Windows build + running Steam client if needed)
RUN mkdir -p /opt/steamcmd && \
    curl -sqL "https://steamcdn-a.akamaihd.net/client/installer/steamcmd_linux.tar.gz" | tar zxvf - -C /opt/steamcmd

WORKDIR /app
COPY dist/ /app/
COPY docker/start-linux.sh /app/start-linux.sh
RUN chmod +x /app/start-linux.sh

VOLUME ["/data/raft", "/data/saves", "/data/wineprefix"]

ENTRYPOINT ["/app/start-linux.sh"]
