FROM mcr.microsoft.com/dotnet/aspnet:9.0 AS base
WORKDIR /app
EXPOSE 8080
ENV ASPNETCORE_URLS=http://+:8080
# Some hosts (e.g. Render) override the port via the PORT env var; Program.cs honors it if set.

FROM mcr.microsoft.com/dotnet/sdk:9.0 AS build
WORKDIR /src
COPY ["Stock.csproj", "./"]
RUN dotnet restore "Stock.csproj"
COPY . .
RUN dotnet build "Stock.csproj" -c Release -o /app/build

FROM build AS publish
RUN dotnet publish "Stock.csproj" -c Release -o /app/publish /p:UseAppHost=false

FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .
ENTRYPOINT ["dotnet", "Stock.dll"]
