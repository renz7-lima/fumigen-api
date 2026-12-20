FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src
COPY FumigenApi.csproj .
RUN dotnet restore
COPY . .
RUN dotnet publish -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:11.0
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_ENVIRONMENT=Production
EXPOSE 8080
# Render/Railway inyectan PORT; Program.cs lo lee. Define DATABASE_URL en el panel.
ENTRYPOINT ["dotnet", "FumigenApi.dll"]
