FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY HomeSentinel.csproj ./
RUN --mount=type=cache,target=/root/.nuget/packages dotnet restore
COPY . ./
RUN --mount=type=cache,target=/root/.nuget/packages dotnet publish -c Release -o /app/publish --no-restore -p:DebugType=None -p:DebugSymbols=false
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra
WORKDIR /app
COPY --from=build /app/publish ./
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "HomeSentinel.dll"]
