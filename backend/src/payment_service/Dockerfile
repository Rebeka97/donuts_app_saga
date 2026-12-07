FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY src/building_blocks/BuildingBlocks.csproj src/building_blocks/
COPY src/payment_service/PaymentService.csproj src/payment_service/
RUN dotnet restore src/payment_service/PaymentService.csproj
COPY src/building_blocks/ src/building_blocks/
COPY src/payment_service/ src/payment_service/
RUN dotnet publish src/payment_service/PaymentService.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
RUN mkdir /data && chown "$APP_UID:$APP_UID" /data
COPY --from=build /app/publish/ ./
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "PaymentService.dll", "--urls", "http://0.0.0.0:8080"]
