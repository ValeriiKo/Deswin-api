FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Deswin.ContactApi.csproj ./
RUN dotnet restore Deswin.ContactApi.csproj
COPY . ./
RUN dotnet publish Deswin.ContactApi.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=build /app/publish ./
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080

# Durable outbox for submissions. The base image user ($APP_UID) must be able to write here.
RUN mkdir -p /app/outbox && chown -R $APP_UID:$APP_UID /app/outbox
VOLUME ["/app/outbox"]

USER $APP_UID
ENTRYPOINT ["dotnet", "Deswin.ContactApi.dll"]
