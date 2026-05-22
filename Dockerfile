# --- build stage ---
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

COPY LogServer.sln ./
COPY src/LogServer/LogServer.csproj src/LogServer/
COPY src/LogClient/LogClient.csproj src/LogClient/
COPY tests/LogServer.Tests/LogServer.Tests.csproj tests/LogServer.Tests/

RUN dotnet restore src/LogServer/LogServer.csproj

COPY src/LogServer/ src/LogServer/
RUN dotnet publish src/LogServer/LogServer.csproj -c Release -o /app/publish \
    /p:UseAppHost=false

# --- runtime stage ---
FROM mcr.microsoft.com/dotnet/runtime:8.0 AS runtime
WORKDIR /app

COPY --from=build /app/publish .

RUN mkdir -p /app/logs && \
    useradd -r -s /usr/sbin/nologin -d /app appuser && \
    chown -R appuser:appuser /app
USER appuser

EXPOSE 5050

ENV LOGSERVER_Server__Host=0.0.0.0 \
    LOGSERVER_Server__Port=5050 \
    LOGSERVER_Writer__FilePath=/app/logs/server.log

ENTRYPOINT ["dotnet", "LogServer.dll"]
