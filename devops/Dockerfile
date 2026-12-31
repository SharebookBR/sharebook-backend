# Build stage
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /app
ARG ENABLE_SIXLABORS_IMAGE_PROCESSING=false

# Copy source code
COPY ShareBook/ ./ShareBook/

# Test the full solution with image processing enabled, then publish the API
# without SixLabors until its license is configured. Override the build arg to
# re-enable it after the license is available.
RUN dotnet restore ShareBook/ShareBook.sln \
    && dotnet build ShareBook/ShareBook.sln -c Debug --no-restore \
    && dotnet test ShareBook/ShareBook.Test.Unit/ShareBook.Test.Unit.csproj -c Debug --no-build --verbosity normal \
    && dotnet test ShareBook/ShareBook.Test.Integration/ShareBook.Test.Integration.csproj -c Debug --no-build --verbosity normal \
    && dotnet restore ShareBook/ShareBook.Api/ShareBook.Api.csproj -p:EnableSixLaborsImageProcessing=${ENABLE_SIXLABORS_IMAGE_PROCESSING} \
    && dotnet build ShareBook/ShareBook.Api/ShareBook.Api.csproj -c Release --no-restore -p:EnableSixLaborsImageProcessing=${ENABLE_SIXLABORS_IMAGE_PROCESSING} \
    && dotnet publish ShareBook/ShareBook.Api/ShareBook.Api.csproj -c Release --no-build -p:EnableSixLaborsImageProcessing=${ENABLE_SIXLABORS_IMAGE_PROCESSING} -o /app/publish --verbosity normal

# Runtime stage
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime

# Instala curl - necessário pro health check funcionar
RUN apt-get update && apt-get install -y curl

WORKDIR /app

# Copy published files
COPY --from=build /app/publish .

# força o ASP.NET Core a escutar na porta 8080
ENV ASPNETCORE_URLS=http://0.0.0.0:8080

# Create non-root user
RUN groupadd -r appuser && useradd -r -g appuser appuser
RUN chown -R appuser:appuser /app
USER appuser

# Expose port
EXPOSE 8080

HEALTHCHECK --interval=30s --timeout=3s --start-period=30s \
  CMD curl -fsS http://127.0.0.1:8080/api/Operations/Ping || exit 1

# Set entry point
ENTRYPOINT ["dotnet", "ShareBook.Api.dll"]

# docker build -t sharebook-api -f devops/Dockerfile .
# docker run -d -p 8080:8080 --name sharebook-api sharebook-api
