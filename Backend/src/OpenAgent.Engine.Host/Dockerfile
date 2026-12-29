# OpenCode 版本由 Backend/opencode.version 锁定（scripts/build-images.* 与 Release 工作流读取该文件传入）；
# latest 仅保留给手动 docker build 的临时构建，升级版本需先通过 --target runtime-tests 真实进程回归。
FROM node:22-bookworm-slim AS opencode
ARG OPENCODE_VERSION=latest
ARG TARGETARCH
RUN case "${TARGETARCH}" in \
      amd64) architecture=x64-baseline ;; \
      arm64) architecture=arm64 ;; \
      *) echo "unsupported TARGETARCH: ${TARGETARCH}" >&2; exit 1 ;; \
    esac \
    && case "${OPENCODE_VERSION}" in \
      1.*) package="opencode-linux-${architecture}" ;; \
      *) package="@opencode/cli-linux-${architecture}" ;; \
    esac \
    && npm install --prefix /opt/opencode --ignore-scripts --no-audit --no-fund "${package}@${OPENCODE_VERSION}" \
    && install -m 755 "/opt/opencode/node_modules/${package}/bin/opencode" /opencode

FROM node:22-bookworm-slim AS pi
RUN npm install --prefix /opt/pi --ignore-scripts --no-audit --no-fund \
      @openma/pi-acp@0.1.8 @earendil-works/pi-coding-agent@1.6.0 \
      @earendil-works/pi-agent-core@1.6.0 @earendil-works/pi-ai@1.6.0

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
ENV NUGET_PACKAGES=/opt/nuget/packages
# libfontconfig1 supplies SkiaSharp; python3 supports real harness execution regressions
# and the scenario summary; procps provides ps for process-recycling scenarios.
RUN apt-get update \
    && apt-get install -y --no-install-recommends libfontconfig1 python3 procps \
    && rm -rf /var/lib/apt/lists/*

# 先只复制解决方案与项目文件还原 NuGet：后续 Backend 源码变化不会使还原层失效。
COPY Backend/OpenAgent.sln Backend/Directory.Build.props Backend/Directory.Packages.props Backend/
COPY Backend/src/OpenAgent.Application/OpenAgent.Application.csproj Backend/src/OpenAgent.Application/
COPY Backend/src/OpenAgent.Capabilities/OpenAgent.Capabilities.csproj Backend/src/OpenAgent.Capabilities/
COPY Backend/src/OpenAgent.Contracts/OpenAgent.Contracts.csproj Backend/src/OpenAgent.Contracts/
COPY Backend/src/OpenAgent.Engine.Host/OpenAgent.Engine.Host.csproj Backend/src/OpenAgent.Engine.Host/
COPY Backend/src/OpenAgent.Engine/OpenAgent.Engine.csproj Backend/src/OpenAgent.Engine/
COPY Backend/src/OpenAgent.Framework/OpenAgent.Framework.csproj Backend/src/OpenAgent.Framework/
COPY Backend/src/OpenAgent.Router/OpenAgent.Router.csproj Backend/src/OpenAgent.Router/
COPY Backend/src/OpenAgent.Runtime.Acp/OpenAgent.Runtime.Acp.csproj Backend/src/OpenAgent.Runtime.Acp/
COPY Backend/src/OpenAgent.Runtime/OpenAgent.Runtime.csproj Backend/src/OpenAgent.Runtime/
COPY Backend/tests/OpenAgent.Application.Tests/OpenAgent.Application.Tests.csproj Backend/tests/OpenAgent.Application.Tests/
COPY Backend/tests/OpenAgent.Architecture.Tests/OpenAgent.Architecture.Tests.csproj Backend/tests/OpenAgent.Architecture.Tests/
COPY Backend/tests/OpenAgent.Capabilities.Tests/OpenAgent.Capabilities.Tests.csproj Backend/tests/OpenAgent.Capabilities.Tests/
COPY Backend/tests/OpenAgent.Contracts.Tests/OpenAgent.Contracts.Tests.csproj Backend/tests/OpenAgent.Contracts.Tests/
COPY Backend/tests/OpenAgent.Engine.Tests/OpenAgent.Engine.Tests.csproj Backend/tests/OpenAgent.Engine.Tests/
COPY Backend/tests/OpenAgent.Framework.Tests/OpenAgent.Framework.Tests.csproj Backend/tests/OpenAgent.Framework.Tests/
COPY Backend/tests/OpenAgent.Router.Tests/OpenAgent.Router.Tests.csproj Backend/tests/OpenAgent.Router.Tests/
COPY Backend/tests/OpenAgent.Runtime.Acp.Tests/OpenAgent.Runtime.Acp.Tests.csproj Backend/tests/OpenAgent.Runtime.Acp.Tests/
COPY Backend/tests/OpenAgent.Runtime.Tests/OpenAgent.Runtime.Tests.csproj Backend/tests/OpenAgent.Runtime.Tests/
# 不带 RID 的 publish 会把 SkiaSharp 全平台原生库与 Windows PDB（约 490MB）一并复制进输出，
# 因此按 BuildKit 的目标平台选择 RID；其余架构没有 .NET 运行时，直接失败。
ARG TARGETARCH
RUN case "${TARGETARCH}" in \
      amd64) rid=linux-x64 ;; \
      arm64) rid=linux-arm64 ;; \
      *) echo "unsupported TARGETARCH: ${TARGETARCH}" >&2; exit 1 ;; \
    esac \
    && dotnet restore Backend/OpenAgent.sln --runtime "${rid}"

# 源码变化只使发布层失效；还原产物（obj/project.assets.json）来自上层。
COPY Backend/ Backend/
RUN case "${TARGETARCH}" in \
      amd64) rid=linux-x64 ;; \
      arm64) rid=linux-arm64 ;; \
      *) echo "unsupported TARGETARCH: ${TARGETARCH}" >&2; exit 1 ;; \
    esac \
    && dotnet publish Backend/src/OpenAgent.Engine.Host/OpenAgent.Engine.Host.csproj \
        --configuration Release \
        --runtime "${rid}" \
        --self-contained false \
        --no-restore \
        --output /app/publish

# 显式目标：真实 Linux OpenCode/Pi + 本地模型/工具链路，不使用外部模型账户。
# 公共测试环境只准备运行时依赖与发布产物，不编译任何测试项目：各套件只编译自己需要的测试程序集。
# 测试程序集与执行统一使用 Release：复用 build 阶段已编译的 Release 依赖，避免 Debug 重编译全部平台程序集。
# 编译阶段保持 root、测试执行前再切换到非 root 应用用户；只修正 /home/app 属主，避免 chown -R /src 生成并拉取巨大的属主层。
# 编译命令使用独立的 HOME=/tmp/build-home，防止 root 编译在 /home/app/.local 下留下不可写目录。
FROM build AS test-base
COPY --from=opencode /opencode /usr/local/bin/opencode
COPY --from=opencode /usr/local/bin/node /usr/local/bin/node
COPY --from=pi /opt/pi /opt/pi
RUN mkdir -p /home/app && chown -R ${APP_UID}:${APP_UID} /home/app
ENV HOME=/home/app
ENV CONFIGURATION=Release
CMD ["sh", "scripts/test-runtime.sh"]

# Runtime.Tests 套件：只编译目标 RID 的 Runtime.Tests 输出。
# 不带 RID 会把全部平台的原生库与 Windows PDB 一起复制进 bin（约 500MB 的缓存层）；
# CI 容器只需要目标平台的运行时资产，输出目录保持不变以便 --no-build。
# 文档与测试脚本位于编译之后：仅修改它们时不会使测试项目的编译缓存层失效。
FROM test-base AS runtime-test-runner
ARG TARGETARCH
RUN case "${TARGETARCH}" in \
      amd64) rid=linux-x64 ;; \
      arm64) rid=linux-arm64 ;; \
      *) echo "unsupported TARGETARCH: ${TARGETARCH}" >&2; exit 1 ;; \
    esac \
    && HOME=/tmp/build-home dotnet build Backend/tests/OpenAgent.Runtime.Tests --configuration Release --no-restore --nologo \
        -p:RuntimeIdentifier="${rid}" -p:SelfContained=false -p:AppendRuntimeIdentifierToOutputPath=false
COPY docs/operations/scenario-regression.md docs/operations/
COPY scripts/scenario-summary.py scripts/test-scenarios.sh scripts/test-runtime.sh scripts/
USER $APP_UID

# Independent stages share the runtime environment. Defer failure until CI has both reports.
FROM runtime-test-runner AS runtime-suite
RUN status=0; sh scripts/test-runtime.sh runtime || status=$?; echo "$status" > /tmp/sse-results/runtime.exit

# SSE 套件直接基于 test-base 编译 Engine.Tests（CI 禁用该阶段缓存），不再为 Runtime.Tests 的编译层付出时间。
FROM test-base AS sse-suite
ARG TARGETARCH
RUN case "${TARGETARCH}" in \
      amd64) rid=linux-x64 ;; \
      arm64) rid=linux-arm64 ;; \
      *) echo "unsupported TARGETARCH: ${TARGETARCH}" >&2; exit 1 ;; \
    esac \
    && HOME=/tmp/build-home dotnet build Backend/tests/OpenAgent.Engine.Tests --configuration Release --no-restore --nologo \
        -p:RuntimeIdentifier="${rid}" -p:SelfContained=false -p:AppendRuntimeIdentifierToOutputPath=false
COPY docs/operations/scenario-regression.md docs/operations/
COPY scripts/scenario-summary.py scripts/test-scenarios.sh scripts/test-runtime.sh scripts/
USER $APP_UID
RUN status=0; sh scripts/test-runtime.sh sse || status=$?; echo "$status" > /tmp/sse-results/sse.exit

FROM scratch AS runtime-test-results
COPY --from=runtime-suite /tmp/sse-results/ /
COPY --from=sse-suite /tmp/sse-results/ /

# CI 将两个套件拆为独立作业并行运行，各自只导出自己的报告和退出码。
FROM scratch AS runtime-results
COPY --from=runtime-suite /tmp/sse-results/ /

FROM scratch AS sse-results
COPY --from=sse-suite /tmp/sse-results/ /

# Local builds still fail directly when either suite fails.
FROM test-base AS runtime-tests
ARG TARGETARCH
RUN case "${TARGETARCH}" in \
      amd64) rid=linux-x64 ;; \
      arm64) rid=linux-arm64 ;; \
      *) echo "unsupported TARGETARCH: ${TARGETARCH}" >&2; exit 1 ;; \
    esac \
    && HOME=/tmp/build-home dotnet build Backend/tests/OpenAgent.Runtime.Tests --configuration Release --no-restore --nologo \
        -p:RuntimeIdentifier="${rid}" -p:SelfContained=false -p:AppendRuntimeIdentifierToOutputPath=false \
    && HOME=/tmp/build-home dotnet build Backend/tests/OpenAgent.Engine.Tests --configuration Release --no-restore --nologo \
        -p:RuntimeIdentifier="${rid}" -p:SelfContained=false -p:AppendRuntimeIdentifierToOutputPath=false
COPY docs/operations/scenario-regression.md docs/operations/
COPY scripts/scenario-summary.py scripts/test-scenarios.sh scripts/test-runtime.sh scripts/
USER $APP_UID
RUN sh scripts/test-runtime.sh

# 显式选择才构建的容量测试目标：生产镜像不安装 ps，也不运行负载测试。
FROM runtime-tests AS capacity-tests
ENV OPENAGENT_TEST_OPENCODE=/usr/local/bin/opencode \
    OPENAGENT_RUN_CAPACITY=1 \
    OPENAGENT_CAPACITY_OUTPUT=/tmp/openagent-capacity.json
CMD ["dotnet", "test", "Backend/tests/OpenAgent.Engine.Tests", "--configuration", "Release", "--no-build", "--nologo", "--filter", "FullyQualifiedName~OpenCodeCapacityTests"]

# 显式目标（#349）：需要 cgroup v2 委托的资源约束真实用例。构建期 /sys/fs/cgroup 通常
# 只读，探测放到运行时：用例按自身 cgroup 路径定位委托根（可用 OPENAGENT_TEST_CGROUP_ROOT
# 显式指向 /sys/fs/cgroup 下的委托目录），不可写时按 OpenCodeCgroupFact 探测结果 Skip。
# docker run 需 --cgroupns=private 并将该 cgroup 目录委托给容器内 APP_UID。
FROM runtime-tests AS runtime-cgroup-tests
ENV OPENAGENT_TEST_OPENCODE=/usr/local/bin/opencode
CMD ["dotnet", "test", "Backend/tests/OpenAgent.Runtime.Tests", "--configuration", "Release", "--no-build", "--nologo", "--filter", "FullyQualifiedName~OpenCodeCgroup"]

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime-base
ARG OPENCODE_VERSION=latest
WORKDIR /app
# python3 与 node 供放行的 OpenCode 原生工具（bash 等）和脚本在容器内执行；
# node 二进制直接取自上方 node:22 构建阶段，OpenCode 本体自包含、不依赖它。
# npm/corepack 不随镜像分发，需要包管理的脚本应走隔离 Runner。
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl python3 python3-pip libfontconfig1 \
    && rm -rf /var/lib/apt/lists/*
COPY --from=build /app/publish/ .
COPY --from=opencode /opencode /usr/local/bin/opencode
COPY --from=opencode /usr/local/bin/node /usr/local/bin/node

LABEL org.opencontainers.image.title="OpenAgent Engine" \
      org.opencontainers.image.source="https://github.com/philfanzhou/OpenAgent" \
      io.openagent.opencode-version="${OPENCODE_VERSION}"

ENV ASPNETCORE_URLS=http://+:5208
ENV HOME=/home/app \
    OpenCode__WorkspaceRoot=/var/lib/openagent/opencode \
    OpenCode__SessionStateRoot=/home/app/openagent-sessions
RUN mkdir -p /home/app/.aspnet/DataProtection-Keys /var/lib/openagent/opencode /home/app/openagent-sessions \
    && chown -R ${APP_UID}:${APP_UID} /home/app /var/lib/openagent \
    && chmod 700 /home/app /var/lib/openagent/opencode /home/app/openagent-sessions
USER $APP_UID
EXPOSE 5208
ENTRYPOINT ["dotnet", "OpenAgent.Engine.Host.dll"]

FROM runtime-base AS runtime-with-pi
COPY --from=pi /opt/pi /opt/pi
ENV Pi__Executable=/opt/pi/node_modules/.bin/openma-pi-acp

FROM runtime-base AS runtime
