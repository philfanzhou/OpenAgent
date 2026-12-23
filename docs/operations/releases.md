# 版本与发布

## 分支规则

- `main` 是发布分支，受保护：只能通过 PR 合并，禁止直接推送、强推和删除，对管理员同样生效。
- 合入 `main` 前 CI 的两项检查（`Backend build and test`、`Frontend build and test`）必须通过，且分支要与 `main` 保持最新。拆分后的前端检查验证平台实际引用的 Chat 镜像，前端源码测试在 OpenAgent.Chat 仓库执行。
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

1. 校验版本号。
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
| `ghcr.io/philfanzhou/openagent-engine:<版本号>-oc<OpenCode 版本>` | 有 | 有 |
| `ghcr.io/philfanzhou/openagent-router:<版本号>` | 有 | 有 |
| Engine 和 Router 的 `latest` | 更新 | 不更新 |

Chat 的 `latest` 由 OpenAgent.Chat 仓库的正式发布更新。使用三个独立的正式镜像时，按[更新正式版](deployment.md#更新正式版)执行 Docker Compose。需要复现某次发布的精确组合时使用部署包中的版本和摘要。

## 部署指定版本

部署包里的 `RELEASE.md` 列出了后端版本标签和与之配套的 Chat 镜像，Chat 版本取自 `deploy/openagent/chat-image`。把三个发布镜像拉取或导入后 retag 为固定本地名称
（`openagent-engine:latest` 等），再按[部署指南](deployment.md)操作。
回滚就是换成旧版本的镜像标签和部署包，重新部署一次。

## 与 OpenAgent.Audit 配套发版

OpenAgent.Audit 的契约测试锁定 OpenAgent 发出的 span 属性名（该仓库的 `tests/test_openagent_contract.py`）。
改动这些属性名时，两个仓库要一起发版，并在 Release 说明里写明配套的版本。建议两个仓库使用相同的主版本号和次版本号。
