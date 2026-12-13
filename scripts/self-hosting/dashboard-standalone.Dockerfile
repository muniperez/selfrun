ARG DASHBOARD_IMAGE
ARG CADDY_IMAGE
FROM ${DASHBOARD_IMAGE} AS dashboard
FROM ${CADDY_IMAGE}
COPY --from=dashboard /opt/dashboard /srv/dashboard
COPY scripts/self-hosting/dashboard-standalone.Caddyfile /etc/caddy/Caddyfile
ENV SELFRUN_DASHBOARD_PORT=8080
ENTRYPOINT ["caddy", "run", "--config", "/etc/caddy/Caddyfile", "--adapter", "caddyfile"]
