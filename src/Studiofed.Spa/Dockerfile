FROM node:24-alpine AS build
WORKDIR /app
COPY src/Studiofed.Spa/package.json src/Studiofed.Spa/package-lock.json ./
RUN npm ci
COPY src/Studiofed.Spa/ .
RUN npm run build

# A stable branch, which gets fixes for about a year: move to the next one each spring. Runs as nginx (101), not root.
FROM nginxinc/nginx-unprivileged:1.30-alpine AS runtime
ARG VERSION=0.0.0-dev
ENV APP_VERSION=$VERSION
ENV API_BASE_URL=/api
# Where nginx finds the API (host:port), and DNS for it from /etc/resolv.conf; see nginx.conf.template.
ENV API_UPSTREAM=web:8080
ENV NGINX_ENTRYPOINT_LOCAL_RESOLVERS=1
COPY src/Studiofed.Spa/nginx.conf.template /etc/nginx/templates/default.conf.template
COPY src/Studiofed.Spa/nginx/page-headers.conf.template /etc/nginx/templates/snippets/page-headers.conf.template
COPY src/Studiofed.Spa/nginx/proxy.conf src/Studiofed.Spa/nginx/api-headers.conf /etc/nginx/snippets/
COPY --chmod=755 src/Studiofed.Spa/docker-entrypoint.d/ /docker-entrypoint.d/
COPY --from=build /app/dist /usr/share/nginx/html
# Written at start, by nginx's user.
USER root
RUN chown nginx /usr/share/nginx/html/env-config.js
USER 101
EXPOSE 8080
