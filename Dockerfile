FROM mcr.microsoft.com/dotnet/sdk:10.0-noble

RUN apt-get update \
    && apt-get install -y --no-install-recommends \
       bash build-essential ca-certificates cmake curl file findutils git gzip \
       jq less libfontconfig1 libx11-6 nano nodejs npm openssh-client pkg-config procps python3 \
       python3-pip python3-venv ripgrep sudo tar unzip wget xvfb xz-utils zip \
    && rm -rf /var/lib/apt/lists/*

WORKDIR /app

COPY release/linux-x64/AI-Bridge-Worker /app/AI-Bridge-Worker
COPY release/linux-x64/appsettings.json /app/appsettings.json
COPY docker-safe /usr/local/bin/docker-safe

RUN chmod 0555 /app/AI-Bridge-Worker /usr/local/bin/docker-safe \
    && chmod 0444 /app/appsettings.json \
    && if ! getent passwd 1000 >/dev/null; then useradd --uid 1000 --create-home --shell /bin/bash snow; fi \
    && USER_NAME="$(getent passwd 1000 | cut -d: -f1)" \
    && printf '%s ALL=(ALL) NOPASSWD: ALL\n' "$USER_NAME" > /etc/sudoers.d/ai-bridge-worker \
    && chmod 0440 /etc/sudoers.d/ai-bridge-worker \
    && mkdir -p /home/snow/.cache /home/snow/.codex /home/snow/.dotnet /home/snow/.nuget /home/snow/.npm \
    && chown -R 1000:1000 /home/snow

ENV HOME=/home/snow \
    XDG_CONFIG_HOME=/home/snow/.config \
    CODEX_HOME=/home/snow/.codex \
    DOTNET_CLI_HOME=/home/snow/.dotnet \
    NUGET_PACKAGES=/home/snow/.nuget/packages \
    npm_config_cache=/home/snow/.npm \
    PATH=/home/snow/.dotnet/tools:/usr/local/bin:/usr/bin:/bin

ENTRYPOINT ["/app/AI-Bridge-Worker"]
