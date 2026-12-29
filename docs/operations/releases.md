# 版本与发布

## 分支规则

- `main` 是发布分支，受保护：只能通过 PR 合并，禁止直接推送、强推和删除，对管理员同样生效。
- 本仓 CI 分别执行 .NET 构建与测试、部署脚本及 Compose 配置校验。部署校验只解析本仓配置，不下载 Chat 源码或镜像。Chat 的构建、测试、镜像验证与发布由 OpenAgent.Chat 仓库负责。
- 合入 `main` 前分支须保持最新并通过两项必需检查。部署校验通常显示为 `Deployment configuration`，面向 `main` 时沿用分支保护要求的名称 `Frontend build and test`。
- `main` 上的 PR 目前不要求审批，作者可以自己合并；未解决的评论会阻止合并。
- `dev` 是日常集成分支，不受保护：可以直接推送，PR 也不必等 CI 通过就能合并。CI 仍会在 PR 和推送时运行，结果仅供参考。

## 版本号规则

格式是 `v<主版本>.<次版本>.<修订号>[-<预发布标识>]`。

| 示例 | 含义 |
|---|---|
| `v0.1.0` | 正式版：Release 正常发布，Engine 和 Router 的 `latest` 指向这个版本 |
| `v0.1.0-rc.1` | 预发布版：Release 标记为 Pre-release，`latest` 不动 |

- 版本号只以 git 标签为准。`Backend/opencode.version` 是 Engine 镜像内嵌的 OpenCode 版本，不是平台版本号。
- 不符合格式的标签发不出来：Release 工作流的第一步 `Validate version tag` 会直接失败，镜像和 Release 都不会产生。
- 标签打在 `main` 的提交上。发布后不移动、不复用同一个标签，这样每个版本都能原样取回。

## 发版步骤

```bash
# 1. 日常改动合入 dev
# 2. 发版时提一个 dev -> main 的 PR，等 CI 通过后合并
# 3. 在 main 的目标提交上打标签并推送
git fetch origin
git tag -a v0.1.0-rc.1 -m "v0.1.0-rc.1" origin/main
git push origin v0.1.0-rc.1
```

推送后 Release 工作流依次执行：

1. 校验版本号并检查同名 Release 和镜像。已有 Release 或镜像指向其他提交时停止。查询超时、鉴权失败或无法确认镜像是否存在时也停止。仅部分镜像已发布时，可从同一提交重试。
2. OpenCode 真实进程回归门禁（Engine 镜像的 `runtime-tests` 目标）。
3. 推送 Engine 和 Router 镜像到 GHCR。Chat 由独立仓库构建，部署包记录配套的镜像摘要。
4. 打包 Compose 部署包。
5. 创建 GitHub Release，附上 `openagent-compose-bundle-v<版本号>.tar.gz` 和它的 `.sha256` 文件。

任何一步失败都不会创建 Release。

> GitHub 只运行标签所在提交里的工作流文件。所以要等包含 Release 工作流的改动合入 `main` 之后，
> 打在 `main` 上的标签才会触发发布。

## 镜像标签

| 标签 | 正式版 | 预发布版 |
|---|---|---|
| `ghcr.io/philfanzhou/openagent-engine:<版本号>` | 有 | 有 |
| `ghcr.io/philfanzhou/openagent-router:<版本号>` | 有 | 有 |
| Engine、Router 和 Chat 各自的 `latest` | 对应仓库发布正式版时更新 | 不更新 |

## 部署指定版本

发布前检查同名 Release 和两个服务的版本标签。只有同一提交的未完成发布可复用已有镜像标签。发布工作流将 Chat 镜像标签解析为摘要并写入部署包的 `RELEASE.md`。默认解析官方 Chat 最新正式版。RC 联调或仓库令牌无法读取 Chat 包时，可设置仓库变量 `OPENAGENT_CHAT_REF`，指定 GHCR 标签或已核验的完整摘要引用。记录摘要不代表完成了跨仓联调。

Chat 与后端分别发布。在线更新见[更新正式版](deployment.md#更新正式版)。离线部署和 RC 联调时，先将所选镜像在本地标记为主 Compose 使用的完整 GHCR 名称和 `latest` 标签。本地构建脚本优先复用本地镜像，支持 OPENAGENT_CHAT_REF 指定镜像。离线导出时将 Chat 的摘要或本地镜像 ID 写入 `openagent-chat.digest`。回滚前请保留各镜像摘要。

在已经部署的主机上，以下示例仅切换 Chat，假定当前目录是部署包根目录。按实际版本替换示例标签。

```bash
sha256sum -c openagent-chat.tar.gz.sha256
docker load -i openagent-chat.tar.gz
docker tag openagent-chat:1.2.3-rc.1 ghcr.io/philfanzhou/openagent.chat:latest
scripts/deploy.sh app
```

旧归档只包含提交号标签，使用 `docker load` 输出的完整镜像名作为 `docker tag` 的来源。若同时更换 Router 或 Engine，也要先为它们设置对应的本地标签。部署脚本执行 `up --no-build --pull never`，镜像变化时重建容器。单独执行 `restart` 无法应用新镜像。导入后不要运行 `scripts/build-images.sh`，否则它会重新构建后端并覆盖本地后端标签。回滚时重新标记旧镜像后再次部署。

## 与 OpenAgent.Audit 配套发版

OpenAgent.Audit 的契约测试锁定 OpenAgent 发出的 span 属性名（该仓库的 `tests/test_openagent_contract.py`）。
改动这些属性名时，两个仓库要一起发版，并在 Release 说明里写明配套的版本。建议两个仓库使用相同的主版本号和次版本号。
