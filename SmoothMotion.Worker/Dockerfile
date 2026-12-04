# The interpolation worker: the service, the interpolator, and the ffmpeg build Jellyfin uses, with its
# VA-API drivers. Build it from the repository root:
#
#   docker build -f SmoothMotion.Worker/Dockerfile -t smoothmotion-worker .

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS service
WORKDIR /src
COPY Directory.Build.props .editorconfig ./
COPY SmoothMotion.Worker/ SmoothMotion.Worker/
RUN dotnet publish SmoothMotion.Worker/SmoothMotion.Worker.csproj -c Release -r linux-x64 --self-contained -o /out

FROM debian:trixie AS runtime
# The dependencies first, on their own, so that a change to the interpolator does not rebuild them.
COPY native/build-runtime.sh /src/native/
RUN WORK=/build bash /src/native/build-runtime.sh
COPY native/smoothmotion-interp/ /src/native/smoothmotion-interp/
RUN WORK=/build bash /src/native/build-runtime.sh

FROM debian:trixie-slim
ARG JELLYFIN_FFMPEG_VERSION=8.1.3-1-trixie
RUN apt-get update \
    && apt-get install -y --no-install-recommends ca-certificates curl gnupg \
    && mkdir -p /etc/apt/keyrings \
    && curl -fsSL https://repo.jellyfin.org/jellyfin_team.gpg.key | gpg --dearmor -o /etc/apt/keyrings/jellyfin.gpg \
    && printf 'Types: deb\nURIs: https://repo.jellyfin.org/master/debian\nSuites: trixie\nComponents: main\nArchitectures: amd64\nSigned-By: /etc/apt/keyrings/jellyfin.gpg\n' \
        > /etc/apt/sources.list.d/jellyfin.sources \
    && apt-get update \
    && apt-get install -y --no-install-recommends "jellyfin-ffmpeg8=${JELLYFIN_FFMPEG_VERSION}" \
    && apt-get purge -y gnupg \
    && apt-get autoremove -y \
    && rm -rf /var/lib/apt/lists/*
COPY --from=runtime /build/runtime /opt/smoothmotion/runtime
COPY --from=service /out /opt/smoothmotion/service
# The licenses of what the image carries: this project's and the .NET runtime's here, the interpolation
# libraries' in the runtime folder, and those of Debian's packages where Debian puts them.
COPY LICENSE /opt/smoothmotion/
COPY --from=service /usr/share/dotnet/LICENSE.txt /usr/share/dotnet/ThirdPartyNotices.txt /opt/smoothmotion/service/licenses/
ENV ASPNETCORE_HTTP_PORTS=8791 \
    Logging__LogLevel__Microsoft.AspNetCore=Warning
EXPOSE 8791
HEALTHCHECK --interval=30s --timeout=5s CMD curl -fsS http://localhost:8791/health || exit 1
ENTRYPOINT ["/opt/smoothmotion/service/SmoothMotion.Worker"]
