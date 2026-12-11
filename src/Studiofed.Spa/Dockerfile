FROM node:24-alpine AS build
WORKDIR /app
COPY src/Studiofed.Spa/package.json src/Studiofed.Spa/package-lock.json ./
RUN npm ci
COPY src/Studiofed.Spa/ .
RUN npm run build

FROM nginx:1.27-alpine AS runtime
ARG VERSION=0.0.0-dev
ENV APP_VERSION=$VERSION
ENV API_BASE_URL=/api
# Where nginx finds the API (host:port), and DNS for it from /etc/resolv.conf; see nginx.conf.template.
ENV API_UPSTREAM=web:8080
ENV NGINX_ENTRYPOINT_LOCAL_RESOLVERS=1
COPY src/Studiofed.Spa/nginx.conf.template /etc/nginx/templates/default.conf.template
COPY src/Studiofed.Spa/docker-entrypoint.d/40-env-config.sh /docker-entrypoint.d/40-env-config.sh
RUN chmod +x /docker-entrypoint.d/40-env-config.sh
COPY --from=build /app/dist /usr/share/nginx/html
EXPOSE 80
