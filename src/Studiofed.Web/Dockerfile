# libvips, built here rather than taken from a package: Alpine's has no Ultra HDR (libultrahdr), and the prebuilt
# NetVips.Native one can't decode HEIC (no HEVC decoder). Only the loaders Studiofed uses are enabled.
FROM alpine:3.25 AS libvips
ARG LIBVIPS_VERSION=8.19.0
ARG LIBVIPS_SHA256=a2eb91459bd12bbe25c5a76e186efb410f56291bec4b8939a40f80228c153464
ARG LIBULTRAHDR_VERSION=2.0.2
ARG LIBULTRAHDR_SHA256=aa8d193bb887c348c419780511dd03b374f4e07af8812b6d3f80c8537cf1ef2c
RUN apk add --no-cache build-base cmake meson samurai pkgconf pax-utils \
    glib-dev expat-dev zlib-dev libjpeg-turbo-dev libpng-dev libwebp-dev cgif-dev libimagequant-dev \
    libheif-dev tiff-dev lcms2-dev libexif-dev highway-dev pango-dev cairo-dev fontconfig-dev
WORKDIR /build
RUN wget -q -O uhdr.tar.gz "https://github.com/google/libultrahdr/archive/refs/tags/v${LIBULTRAHDR_VERSION}.tar.gz" \
    && echo "${LIBULTRAHDR_SHA256}  uhdr.tar.gz" | sha256sum -c - \
    && tar xzf uhdr.tar.gz \
    && cmake -S "libultrahdr-${LIBULTRAHDR_VERSION}" -B uhdr-build -G Ninja -DCMAKE_BUILD_TYPE=Release \
        -DCMAKE_INSTALL_PREFIX=/usr/local -DCMAKE_INSTALL_LIBDIR=lib -DUHDR_BUILD_EXAMPLES=OFF -DUHDR_BUILD_TESTS=OFF \
    && cmake --build uhdr-build \
    && cmake --install uhdr-build
RUN wget -q -O vips.tar.xz "https://github.com/libvips/libvips/releases/download/v${LIBVIPS_VERSION}/vips-${LIBVIPS_VERSION}.tar.xz" \
    && echo "${LIBVIPS_SHA256}  vips.tar.xz" | sha256sum -c - \
    && tar xJf vips.tar.xz \
    && cd "vips-${LIBVIPS_VERSION}" \
    && meson setup build --prefix=/usr/local --libdir=lib --buildtype=release --auto-features=disabled \
        -Dmodules=disabled -Dintrospection=disabled -Dcplusplus=false -Ddeprecated=false -Dexamples=false \
        -Djpeg=enabled -Duhdr=enabled -Dpng=enabled -Dwebp=enabled -Dcgif=enabled -Dimagequant=enabled \
        -Dheif=enabled -Dtiff=enabled -Dlcms=enabled -Dexif=enabled -Dhighway=enabled -Dzlib=enabled \
        -Dpangocairo=enabled -Dfontconfig=enabled \
    && meson compile -C build \
    && meson install -C build \
    && /usr/local/bin/vips --vips-config
# Only the shared libraries are kept, with the Alpine packages they need listed for the stages that copy them.
RUN rm -rf /usr/local/lib/*.a /usr/local/lib/pkgconfig /usr/local/lib/cmake \
    && scanelf --needed --nobanner --format '%n#p' --recursive /usr/local/lib \
        | tr ',' '\n' | sort -u \
        | awk 'system("[ -e /usr/local/lib/" $1 " ]") == 0 { next } { print "so:" $1 }' > /usr/local/share/vips-runtime-deps

FROM mcr.microsoft.com/dotnet/sdk:11.0-alpine3.25 AS build
WORKDIR /src

COPY ["Directory.Build.props", ".editorconfig", "./"]
COPY ["src/Studiofed.Web/Studiofed.Web.csproj", "src/Studiofed.Web/"]
RUN dotnet restore "src/Studiofed.Web/Studiofed.Web.csproj"

COPY . .
RUN dotnet publish "src/Studiofed.Web/Studiofed.Web.csproj" -c Release -o /app/publish /p:UseAppHost=false

# The test runner: the SDK with the same libvips as production (see docker-compose.test.yml and the Build workflow).
FROM mcr.microsoft.com/dotnet/sdk:11.0-alpine3.25 AS test
COPY --from=libvips /usr/local/lib/ /usr/local/lib/
COPY --from=libvips /usr/local/share/vips-runtime-deps /tmp/vips-runtime-deps
RUN apk add --no-cache fontconfig font-dejavu libheif-libde265 $(cat /tmp/vips-runtime-deps) && rm /tmp/vips-runtime-deps
WORKDIR /workspace

FROM mcr.microsoft.com/dotnet/aspnet:11.0-alpine3.25 AS runtime
ARG VERSION=0.0.0-dev
ENV APP_VERSION=$VERSION
WORKDIR /app
# Watermarks are drawn with the system sans font (libvips finds it through fontconfig). libheif-libde265 is the
# plugin libheif decodes HEIC (HEVC) with; it's loaded at run time, so nothing links to it.
COPY --from=libvips /usr/local/lib/ /usr/local/lib/
COPY --from=libvips /usr/local/share/vips-runtime-deps /tmp/vips-runtime-deps
RUN apk add --no-cache fontconfig font-dejavu libheif-libde265 $(cat /tmp/vips-runtime-deps) && rm /tmp/vips-runtime-deps \
    && fc-cache -f
COPY --from=build /app/publish .

# The .NET images listen on 8080 by themselves (ASPNETCORE_HTTP_PORTS).
EXPOSE 8080
# The .NET images' own user (1654). It decodes images from strangers with native libraries, so not as root. Nothing
# but temporary files is written to disk.
USER $APP_UID
ENTRYPOINT ["dotnet", "Studiofed.Web.dll"]
