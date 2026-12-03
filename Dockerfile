FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY ClinicBot.csproj .
RUN dotnet restore ClinicBot.csproj
# .dockerignore keeps appsettings.*.json (local secrets), data/ (patient data), bin/ and obj/ out of this copy.
COPY . .
RUN dotnet publish ClinicBot.csproj -c Release -o /out --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /out .
# Run as the image's non-root "app" user; it must own the data folder to save appointments.
RUN mkdir -p /app/data && chown $APP_UID /app/data
USER $APP_UID
ENV ASPNETCORE_URLS=http://+:8080
VOLUME /app/data
EXPOSE 8080
ENTRYPOINT ["dotnet", "ClinicBot.dll"]
