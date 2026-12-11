# syntax=docker/dockerfile:1
# Build context: repository root.  docker build -f tools/demo-seed/Dockerfile .

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props ./
COPY tools/demo-seed/ tools/demo-seed/
RUN dotnet publish tools/demo-seed/PayFlow.DemoSeed.csproj -c Release -o /app /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/runtime:10.0-noble-chiseled AS runtime
WORKDIR /app
COPY --from=build /app .
ENTRYPOINT ["dotnet", "PayFlow.DemoSeed.dll"]
