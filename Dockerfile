FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/OddsWatcher/OddsWatcher.csproj src/OddsWatcher/
RUN dotnet restore src/OddsWatcher
COPY src/OddsWatcher src/OddsWatcher
RUN dotnet publish src/OddsWatcher -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
# Ključevi kojima su potpisane forme; bez njih posle restarta "Sačuvaj" ne prolazi dok se strana ne osveži.
RUN mkdir -p /home/app/.aspnet/DataProtection-Keys && chown -R app:app /home/app/.aspnet
USER app
ENTRYPOINT ["dotnet", "OddsWatcher.dll"]
