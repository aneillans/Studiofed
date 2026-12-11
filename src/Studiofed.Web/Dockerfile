FROM mcr.microsoft.com/dotnet/sdk:11.0-alpine3.25 AS build
WORKDIR /src

COPY ["src/Studiofed.Web/Studiofed.Web.csproj", "src/Studiofed.Web/"]
RUN dotnet restore "src/Studiofed.Web/Studiofed.Web.csproj"

COPY . .
RUN dotnet publish "src/Studiofed.Web/Studiofed.Web.csproj" -c Release -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:11.0-alpine3.25 AS runtime
ARG VERSION=0.0.0-dev
ENV APP_VERSION=$VERSION
WORKDIR /app
# Watermarks are drawn with the system sans font (libvips finds it through fontconfig).
RUN apk add --no-cache fontconfig font-dejavu
COPY --from=build /app/publish .

ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "Studiofed.Web.dll"]

