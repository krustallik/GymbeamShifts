FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY ["GymBeamShiftsController.sln", "./"]
COPY ["GymBeamShiftsControllerX/GymBeamShiftsControllerX.csproj", "GymBeamShiftsControllerX/"]
RUN dotnet restore "GymBeamShiftsControllerX/GymBeamShiftsControllerX.csproj"

COPY . .
RUN dotnet publish "GymBeamShiftsControllerX/GymBeamShiftsControllerX.csproj" -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/runtime:10.0 AS runtime

# The .NET 10 images are Ubuntu, where Chromium exists only as a snap. Debian has a normal package and its driver.
FROM debian:trixie-slim AS final
WORKDIR /app

RUN apt-get update && apt-get install -y --no-install-recommends \
    chromium \
    chromium-driver \
    curl \
    ca-certificates \
    fonts-liberation \
    libicu76 \
    tzdata \
    && rm -rf /var/lib/apt/lists/* \
    && groupadd --gid 1654 app \
    && useradd --uid 1654 --gid app --create-home app

COPY --from=runtime /usr/share/dotnet /usr/share/dotnet
RUN ln -s /usr/share/dotnet/dotnet /usr/bin/dotnet

ENV DOTNET_RUNNING_IN_CONTAINER=true
ENV CHROME_BIN=/usr/bin/chromium
ENV DOTNET_EnableDiagnostics=0

RUN mkdir -p /app/runtime-data \
    && chown -R app:app /app

COPY --from=build --chown=app:app /app/publish .

USER app
ENTRYPOINT ["dotnet", "GymBeamShiftsControllerX.dll"]
