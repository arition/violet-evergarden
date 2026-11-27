# Builds the optional Playwright renderer sidecar. Build from the repository root:
#   docker build -f deploy/renderer.Dockerfile -t violet/renderer:local .

ARG NODE_IMAGE=docker.io/library/node:24-bookworm-slim

FROM ${NODE_IMAGE} AS build
ENV CI=true
RUN npm install --global --no-fund --no-audit pnpm@12.20.0
WORKDIR /src
COPY package.json pnpm-lock.yaml pnpm-workspace.yaml ./
COPY src/web/package.json src/web/
COPY src/renderer/package.json src/renderer/
COPY src/extension/package.json src/extension/
RUN pnpm install --frozen-lockfile --filter renderer
COPY src/renderer/ src/renderer/
RUN pnpm --filter renderer build && pnpm --filter renderer deploy --prod /out

FROM ${NODE_IMAGE} AS renderer
ENV NODE_ENV=production \
    PLAYWRIGHT_BROWSERS_PATH=/ms-playwright \
    RENDERER_HOST=0.0.0.0 \
    RENDERER_PORT=3000
WORKDIR /app
COPY --from=build /out/package.json ./
COPY --from=build /out/node_modules ./node_modules
COPY --from=build /out/dist ./dist
# Installs the headless Chromium build that matches the pinned Playwright, plus its system libraries.
RUN node node_modules/playwright/cli.js install --with-deps --only-shell chromium \
    && rm -rf /var/lib/apt/lists/* \
    && useradd --system --create-home --home-dir /home/renderer --shell /usr/sbin/nologin renderer
# Chromium runs with its sandbox, which needs an unprivileged user and a container profile that allows user namespaces.
USER renderer
EXPOSE 3000
ENTRYPOINT ["node", "dist/server.js"]
