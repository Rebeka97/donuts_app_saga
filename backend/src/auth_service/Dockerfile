FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY src/auth_service/AuthService.csproj src/auth_service/
RUN dotnet restore src/auth_service/AuthService.csproj
COPY src/auth_service/ src/auth_service/
RUN dotnet publish src/auth_service/AuthService.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
RUN mkdir /data && chown "$APP_UID:$APP_UID" /data
COPY --from=build /app/publish/ ./
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "AuthService.dll", "--urls", "http://0.0.0.0:8080"]
