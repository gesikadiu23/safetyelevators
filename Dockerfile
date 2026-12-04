# Build
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY nuget.config ./
COPY src/SafetyElevators.Core/SafetyElevators.Core.csproj src/SafetyElevators.Core/
COPY src/SafetyElevators.Web/SafetyElevators.Web.csproj src/SafetyElevators.Web/
# Restore early so the package download is cached; publish restores again once the full source (incl. .razor files) is present.
RUN dotnet restore src/SafetyElevators.Web/SafetyElevators.Web.csproj
COPY src/ src/
RUN dotnet publish src/SafetyElevators.Web/SafetyElevators.Web.csproj -c Release -o /app/publish -p:UseAppHost=false

# Run
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
ENV ASPNETCORE_ENVIRONMENT=Production \
    ASPNETCORE_FORWARDEDHEADERS_ENABLED=true \
    ASPNETCORE_HTTP_PORTS=8080 \
    Storage__DataPath=/app/data
COPY --from=build /app/publish .
COPY docker-entrypoint.sh /usr/local/bin/docker-entrypoint.sh
RUN chmod +x /usr/local/bin/docker-entrypoint.sh && mkdir -p /app/data
EXPOSE 8080
# The entrypoint fixes ownership of the data folder (a mounted disk may belong to root), then runs the app as the non-root "app" user.
ENTRYPOINT ["/usr/local/bin/docker-entrypoint.sh"]
