FROM node:22-alpine AS build
WORKDIR /src

COPY modules/dashboard/package*.json modules/dashboard/
RUN cd modules/dashboard && npm ci

COPY modules/dashboard modules/dashboard

RUN cd modules/dashboard && npm run build

FROM busybox:1.37.0
COPY --from=build /src/modules/dashboard/dist /opt/dashboard
COPY LICENSE /opt/dashboard/LICENSE
COPY LICENSES /opt/dashboard/licenses
COPY modules/dashboard/publish-assets.sh /usr/local/bin/publish-assets
ENTRYPOINT ["/bin/sh", "/usr/local/bin/publish-assets"]
