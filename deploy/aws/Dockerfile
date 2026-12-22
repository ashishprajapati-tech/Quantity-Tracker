# Central server image (QTC-CR-003). Build from the repository root:
#   docker build -f deploy/aws/Dockerfile -t qtc-central .
# Builds for the machine it runs on (arm64 on a Graviton EC2 instance, amd64 elsewhere).

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props nuget.config ./
COPY src/QuantityTracker.Core/QuantityTracker.Core.csproj src/QuantityTracker.Core/
COPY src/QuantityTracker.Contracts/QuantityTracker.Contracts.csproj src/QuantityTracker.Contracts/
COPY src/QuantityTracker.Central/QuantityTracker.Central.csproj src/QuantityTracker.Central/
RUN dotnet restore src/QuantityTracker.Central/QuantityTracker.Central.csproj
COPY src/QuantityTracker.Core/ src/QuantityTracker.Core/
COPY src/QuantityTracker.Contracts/ src/QuantityTracker.Contracts/
COPY src/QuantityTracker.Central/ src/QuantityTracker.Central/
RUN dotnet publish src/QuantityTracker.Central/QuantityTracker.Central.csproj -c Release -o /app --no-restore

# Debian-based runtime: it carries ICU and the time zone database, which the server needs for zones such as Asia/Kolkata.
FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
# Amazon RDS certificate authorities, so the server can verify the database's TLS certificate (SSL Mode=VerifyFull).
RUN mkdir -p /etc/qtc && chmod 755 /etc/qtc
ADD --chmod=644 https://truststore.pki.rds.amazonaws.com/global/global-bundle.pem /etc/qtc/rds-global-bundle.pem
COPY --from=build /app .
ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_gcServer=0
EXPOSE 8080
USER app
ENTRYPOINT ["dotnet", "QuantityTracker.Central.dll"]
