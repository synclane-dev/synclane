# Where an AI assistant writes a contestant: the .NET SDK, psql, and Claude Code, and nothing of this repository.
# A fresh container has no settings, memory, plugins or instructions, so the assistant starts from the prompt alone.
FROM mcr.microsoft.com/dotnet/sdk:10.0

ARG CLAUDE_CODE_VERSION=2.1.353
RUN apt-get update \
 && apt-get install -y --no-install-recommends nodejs npm postgresql-client \
 && npm install -g "@anthropic-ai/claude-code@${CLAUDE_CODE_VERSION}" \
 && npm cache clean --force \
 && rm -rf /var/lib/apt/lists/* \
 && useradd --create-home --shell /bin/bash dev \
 && mkdir /work && chown dev /work

COPY samples/OneYear/Generation/entry.sh /usr/local/bin/generate-contestant
USER dev
WORKDIR /work
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
ENTRYPOINT ["/bin/sh", "/usr/local/bin/generate-contestant"]
