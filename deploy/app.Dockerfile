# Builds the Violet Evergarden app image: the .NET API, the built web workspace, an EF Core migration bundle,
# and the pinned local inference models. Build from the repository root:
#   docker build -f deploy/app.Dockerfile -t violet/app:local .

ARG DOTNET_SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:10.0
ARG DOTNET_RUNTIME_IMAGE=mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra
ARG NODE_IMAGE=docker.io/library/node:24-bookworm-slim
ARG PYTHON_IMAGE=docker.io/library/python:3.13-slim-bookworm

# Web workspace. The output is static files, so it builds on the build host's architecture.
FROM --platform=$BUILDPLATFORM ${NODE_IMAGE} AS web
ENV CI=true
RUN npm install --global --no-fund --no-audit pnpm@12.20.0
WORKDIR /src
COPY package.json pnpm-lock.yaml pnpm-workspace.yaml ./
COPY src/web/package.json src/web/
COPY src/renderer/package.json src/renderer/
COPY src/extension/package.json src/extension/
RUN pnpm install --frozen-lockfile --filter web
COPY src/web/ src/web/
RUN pnpm --filter web build

# Local inference models. prepare_models.py checks each download's SHA-256 before use;
# sha256sum then checks each output against the hashes the API verifies at startup.
FROM --platform=$BUILDPLATFORM ${PYTHON_IMAGE} AS models
ENV PIP_DISABLE_PIP_VERSION_CHECK=1 PIP_NO_CACHE_DIR=1 PIP_ROOT_USER_ACTION=ignore
WORKDIR /work
COPY deploy/local-models.requirements.txt ./
RUN python -m pip install --require-hashes --only-binary=:all: -r local-models.requirements.txt
RUN python -m pip download --no-deps --only-binary=:all: --python-version 3.12 rapidocr-onnxruntime==1.4.4 -d downloads \
    && python -c "import urllib.request as r; \
r.urlretrieve('https://huggingface.co/onnx-community/siglip-base-patch16-224-ONNX/resolve/9f0328bdd0eb4f62d0f6c10625f43d882b32102b/onnx/model_int8.onnx?download=true', 'downloads/siglip-paired-int8.onnx'); \
r.urlretrieve('https://huggingface.co/google/siglip-base-patch16-224/resolve/7fd15f0689c79d79e38b1c2e2e2370a7bf2761ed/tokenizer.json', 'downloads/tokenizer.json')"
COPY src/backend/Violet.Tests/Fixtures/LocalEnrichment/prepare_models.py ./
COPY deploy/local-models.sha256 deploy/local-models.NOTICE.txt ./
RUN python prepare_models.py downloads /models \
    && (cd /models && sha256sum --check --strict /work/local-models.sha256) \
    && cp local-models.NOTICE.txt /models/NOTICE.txt \
    && cp "$(python -c "import importlib.metadata as m; print(next(f.locate() for f in m.files('onnx') if f.name == 'LICENSE'))")" /models/LICENSE-Apache-2.0.txt \
    && chmod 0444 /models/* && chmod 0555 /models

# API, migration bundle, and the notices for the bundled libvips binaries (LGPL-3.0-or-later and others).
FROM --platform=$BUILDPLATFORM ${DOTNET_SDK_IMAGE} AS backend
ARG TARGETARCH
WORKDIR /src
COPY src/backend/.config/ .config/
COPY src/backend/Violet.Core/Violet.Core.csproj Violet.Core/
COPY src/backend/Violet.Infrastructure/Violet.Infrastructure.csproj Violet.Infrastructure/
COPY src/backend/Violet.Api/Violet.Api.csproj Violet.Api/
RUN dotnet tool restore && dotnet restore Violet.Api/Violet.Api.csproj -a "$TARGETARCH"
COPY src/backend/Violet.Core/ Violet.Core/
COPY src/backend/Violet.Infrastructure/ Violet.Infrastructure/
COPY src/backend/Violet.Api/ Violet.Api/
RUN dotnet publish Violet.Api/Violet.Api.csproj --configuration Release -a "$TARGETARCH" --no-restore --output /out/app
# The bundle applies migrations as a one-off job. It reads ConnectionStrings__Violet like the API.
RUN case "$TARGETARCH" in amd64) runtime=linux-x64 ;; arm64) runtime=linux-arm64 ;; *) echo "Unsupported TARGETARCH: $TARGETARCH" >&2; exit 1 ;; esac \
    && ASPNETCORE_ENVIRONMENT=Production dotnet ef migrations bundle --project Violet.Infrastructure --startup-project Violet.Api \
        --configuration Release --target-runtime "$runtime" --output /out/efbundle \
    && mkdir -m 0700 /out/keys \
    && mkdir /out/licenses \
    && cp "$HOME/.nuget/packages/netvips.native.$runtime/"*/THIRD-PARTY-NOTICES.md /out/licenses/libvips-THIRD-PARTY-NOTICES.md

# Runtime: Ubuntu chiseled ASP.NET Core with ICU, no shell or package manager, running as the non-root app user.
FROM ${DOTNET_RUNTIME_IMAGE} AS app
WORKDIR /app
COPY --from=backend /out/app ./
COPY --from=backend /out/efbundle ./efbundle
COPY --from=backend /out/licenses ./licenses
# Chiseled runtime has no shell, so copy an empty 0700 directory to initialize the key volume for $APP_UID.
COPY --from=backend --chown=$APP_UID:$APP_UID /out/keys /data/keys
COPY --from=web /src/src/web/dist ./wwwroot
COPY --from=models /models ./models
ENV ASPNETCORE_ENVIRONMENT=Production \
    ASPNETCORE_HTTP_PORTS=8080 \
    Ingestion__BlobRoot=/data/blobs \
    LocalEnrichment__ModelDirectory=/app/models \
    DOTNET_BUNDLE_EXTRACT_BASE_DIR=/tmp \
    Logging__LogLevel__Microsoft.EntityFrameworkCore.Database.Command=Warning
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "Violet.Api.dll"]
