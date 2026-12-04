FROM mcr.microsoft.com/dotnet/sdk:11.0

USER root
RUN apt-get update \
    && apt-get install -y --no-install-recommends \
        jq \
        python3 \
        ripgrep \
    && apt-get distclean

USER app
