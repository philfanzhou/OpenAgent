using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Unicode;
using Microsoft.Extensions.Logging;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Runtime;
using OpenAgent.Contracts.Security;
using OpenAgent.Runtime.Acp.Client;
using OpenAgent.Runtime.Acp.Processes;
using OpenAgent.Runtime.Acp.Protocol;
using OpenAgent.Runtime.Acp.Rpc;

namespace OpenAgent.Runtime.OpenCode;

/// <summary>解析后的进程启动规格，可直接作为 AcpProcess 的命令与参数。</summary>
/// <param name="ShellFallback">true 表示经 cmd.exe 转发 npm shell shim，仅 Windows 兜底路径使用。</param>
/// <param name="Source">实际命中的文件路径，用于日志。</param>
internal sealed record OpenCodeLaunchSpec(
    string FileName,
    IReadOnlyList<string> Arguments,
    bool ShellFallback = false,
    string? Source = null);

/// <summary>
/// OpenCode 进程启动的单点：先解析可执行文件（显式路径优先，其次 PATH 直接命中与 npm
/// 安装布局——包内 bin、平台可选包、默认全局根，Windows 最后经 cmd.exe 转发 shell shim 兜底），
/// 再按本轮调用生成受控启动配置与环境白名单。
/// </summary>
internal static class OpenCodeProcess
{
    internal static OpenCodeLaunchSpec WithArguments(OpenCodeLaunchSpec launch, IReadOnlyList<string> arguments) =>
        launch.ShellFallback
            ? launch with { Arguments = ["/d", "/s", "/c", string.Join(' ', new[] { Quote(launch.Source!) }.Concat(arguments.Select(Quote)))] }
            : launch with { Arguments = arguments };

    public static OpenCodeLaunchSpec Resolve(OpenCodeOptions options)
    {
        bool windows = OperatingSystem.IsWindows();
        return ResolveCore(
            options.Executable,
            options.Arguments,
            SplitPath(Environment.GetEnvironmentVariable("PATH") ?? string.Empty, windows),
            windows,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm"));
    }

    internal static OpenCodeLaunchSpec ResolveCore(
        string configured,
        IReadOnlyList<string> arguments,
        IReadOnlyList<string> pathEntries,
        bool windows,
        string npmDefaultRoot)
    {
        string name = string.IsNullOrWhiteSpace(configured) ? "opencode" : configured.Trim();
        if (ContainsSeparator(name))
        {
            if (File.Exists(name))
            {
                return new(name, arguments, Source: name);
            }
            throw new AgentException(
                AgentErrorCode.ConfigurationError,
                $"OpenCode executable '{name}' does not exist. Fix the OpenCode:Executable setting.");
        }
        if (windows)
        {
            foreach (string dir in pathEntries)
            {
                foreach (string candidate in WindowsCandidates(dir, name))
                {
                    if (File.Exists(candidate))
                    {
                        return new(candidate, arguments, Source: candidate);
                    }
                }
            }
            // npm 默认全局根（%APPDATA%\npm）不一定在 PATH 上，单独兜一次。
            foreach (string candidate in WindowsCandidates(npmDefaultRoot, name))
            {
                if (File.Exists(candidate))
                {
                    return new(candidate, arguments, Source: candidate);
                }
            }
            // npm 未来版本若只装 shell shim（.cmd/.bat），经 cmd.exe 转发保住可用性。
            foreach (string dir in pathEntries)
            {
                foreach (string extension in new[] { ".cmd", ".bat" })
                {
                    string shim = Path.Combine(dir, name + extension);
                    if (File.Exists(shim))
                    {
                        // /s 语义下 cmd 会剥掉最外层引号，整个命令串必须作为单个参数传入。
                        string command = string.Join(' ', [Quote(shim), .. arguments.Select(Quote)]);
                        return new("cmd.exe", ["/d", "/s", "/c", command], ShellFallback: true, Source: shim);
                    }
                }
            }
        }
        else
        {
            foreach (string dir in pathEntries)
            {
                foreach (string candidate in UnixCandidates(dir, name))
                {
                    if (File.Exists(candidate))
                    {
                        return new(candidate, arguments, Source: candidate);
                    }
                }
            }
        }
        throw new AgentException(
            AgentErrorCode.DependencyUnavailable,
            $"OpenCode executable '{name}' was not found on PATH or in npm install roots. "
            + "Install opencode (npm install -g @opencode/cli) or set OpenCode:Executable to an absolute path.");
    }

    private static IEnumerable<string> WindowsCandidates(string dir, string name)
    {
        string executable = Path.Combine(dir, name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name : name + ".exe");
        yield return executable;
        string stem = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? name[..^".exe".Length]
            : name;
        // npm 自定义全局前缀（如 D:\nodejs）会把前缀目录放进 PATH，
        // 包体与平台二进制位于其 node_modules 下，无法靠扩展名规则命中。
        yield return Path.Combine(dir, "node_modules", "@opencode", "cli", "bin", stem + ".exe");
        if (RuntimeInformation.OSArchitecture == Architecture.Arm64)
        {
            yield return Path.Combine(dir, "node_modules", "@opencode", "cli-windows-arm64", "bin", stem + ".exe");
        }
        yield return Path.Combine(dir, "node_modules", "@opencode", "cli-windows-x64-baseline", "bin", stem + ".exe");
        yield return Path.Combine(dir, "node_modules", "@opencode", "cli-windows-x64", "bin", stem + ".exe");
        yield return Path.Combine(dir, "node_modules", "opencode-ai", "bin", stem + ".exe");
        yield return Path.Combine(dir, "node_modules", "opencode-windows-x64", "bin", stem + ".exe");
        yield return Path.Combine(dir, "node_modules", "opencode-windows-x64-baseline", "bin", stem + ".exe");
    }

    private static IEnumerable<string> UnixCandidates(string dir, string name)
    {
        yield return Path.Combine(dir, name);
        // 前缀 bin 目录不在 PATH 时（nvm、项目内 tools 目录），按 node_modules 布局探测。
        yield return Path.Combine(dir, "node_modules", "@opencode", "cli", "bin", name + ".exe");
        yield return Path.Combine(dir, "node_modules", "opencode-ai", "bin", name);
        yield return Path.Combine(dir, "node_modules", ".bin", name);
    }

    private static bool ContainsSeparator(string value)
    {
        return value.Contains('/') || value.Contains('\\') || Path.IsPathRooted(value);
    }

    internal static List<string> SplitPath(string pathVariable, bool windows)
    {
        List<string> dirs = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (string entry in pathVariable.Split(windows ? ';' : ':'))
        {
            string dir = entry.Trim().Trim('"');
            if (dir.Length > 0 && seen.Add(dir))
            {
                dirs.Add(dir);
            }
        }
        return dirs;
    }

    private static string Quote(string value)
    {
        return value.Contains(' ') ? "\"" + value + "\"" : value;
    }

    /// <summary>
    /// 从继承的 PATH 中剔除 Windows 商店别名目录（%LOCALAPPDATA%\Microsoft\WindowsApps）。
    /// 别名是 AppModel 激活的交互会话设施：在受控子进程环境（无 LOCALAPPDATA、USERPROFILE
    /// 被重定向）下按名解析到别名会挂死进程而非报错，且别名目录掩盖了 PATH 中靠后的真实
    /// 安装（如 python.org 安装管理器的 AppData\Local\Python\bin）。非 Windows 或不含该
    /// 目录时原样返回。
    /// </summary>
    internal static string FilterWindowsStoreAliases(string pathValue)
    {
        if (!OperatingSystem.IsWindows())
        {
            return pathValue;
        }
        string aliasDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps");
        List<string> kept = [];
        foreach (string entry in pathValue.Split(';'))
        {
            string trimmed = entry.Trim().Trim('"');
            bool isAlias = trimmed.Length > 0
                && (string.Equals(trimmed, aliasDir, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(trimmed.TrimEnd('\\') + "\\", aliasDir + "\\", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(trimmed, "%LOCALAPPDATA%\\Microsoft\\WindowsApps", StringComparison.OrdinalIgnoreCase));
            if (!isAlias)
            {
                kept.Add(entry);
            }
        }
        return string.Join(';', kept);
    }

    internal static async Task<(AcpProcess Process, AcpClient Client, InitializeResponse Initialized, OpenCodeCgroupController? Group)> StartAsync(
        AcpProcessOptions start, AcpConnectionOptions options, OpenCodeOptions limits, ILogger logger, CancellationToken ct)
    {
        AcpProcess process = AcpProcess.Start(start);
        AcpClient? client = null;
        OpenCodeCgroupController? group = null;
        try
        {
            // Attach before ACP initialization so tools launched by the handshake inherit the worker quota.
            group = OpenCodeCgroupController.TryCreate(limits, process.Id, process.Kill, logger);
            // Route unexpected handler exceptions into our logger; the ACP library itself
            // has no logging dependency and would otherwise only return an opaque -32603.
            AcpConnectionOptions observed = options with
            {
                OnHandlerException = (error, method) =>
                    logger.LogError(error, "ACP request handler '{Method}' failed unexpectedly.", method),
            };
            client = new AcpClient(process.Transport, options: observed);
            InitializeResponse initialized = await client.InitializeAsync(new("OpenAgent", "1"), ct).ConfigureAwait(false);
            return (process, client, initialized, group);
        }
        catch
        {
            await StopAsync(client, process, logger).ConfigureAwait(false);
            bool oomKilled = group?.OomKilled == true;
            group?.Dispose();
            if (oomKilled) throw OpenCodeErrorClassifier.MemoryLimitExceeded();
            throw;
        }
    }

    internal static async Task StopAsync(AcpClient? client, AcpProcess? process, ILogger logger)
    {
        foreach (IAsyncDisposable? resource in new IAsyncDisposable?[] { client, process })
        {
            if (resource is null) continue;
            try { await resource.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { OpenCodeLog.CleanupFailure(logger, resource.GetType().Name, error.GetType().Name); }
        }
    }

    internal static AcpProcessOptions Create(
        OpenCodeLaunchSpec launch, RuntimeInvocation invocation, IReadOnlyList<string> allowedNativeTools, string home)
    {
        var environment = new Dictionary<string, string>();
        // 进程主目录与轮次工作区分离：进程保活跨轮次复用时，轮次工作区（ACP 会话 cwd）仍可立即回收。
        foreach (KeyValuePair<string, string> variable in StateVariables)
        {
            string path = Path.Combine(home, ".state", variable.Value);
            OpenCodeWorkspace.CreatePrivateDirectory(path);
            environment[variable.Key] = path;
        }
        // OpenCode 会为 XDG 配置目录与 OPENCODE_CONFIG_DIR 各启动一次后台依赖安装；平台不加载 JS 配置插件。
        OpenCodeConfigDependencies.Seed(Path.Combine(environment["XDG_CONFIG_HOME"], "opencode"));
        OpenCodeConfigDependencies.Seed(environment["OPENCODE_CONFIG_DIR"]);
        string? instructionsPath = null;
        if (!string.IsNullOrWhiteSpace(invocation.Instructions))
        {
            instructionsPath = Path.GetFullPath(Path.Combine(environment["OPENCODE_CONFIG_DIR"], "agent-instructions.md"));
            FileInfo file = new(instructionsPath);
            if (file.Exists || file.LinkTarget is not null) OpenCodeWorkspace.RejectLink(file);
            File.WriteAllText(instructionsPath, invocation.Instructions);
        }
        foreach (KeyValuePair<string, string> variable in SharedEnvironment(invocation, allowedNativeTools, instructionsPath))
        {
            environment.Add(variable.Key, variable.Value);
        }
        return new AcpProcessOptions(launch.FileName, launch.Arguments)
        {
            WorkingDirectory = home,
            EnvironmentMode = AcpEnvironmentMode.AllowList,
            Environment = environment
        };
    }

    // These are process-private storage paths, not an OS identity or sandbox boundary.
    internal static readonly Dictionary<string, string> StateVariables = new()
    {
        ["HOME"] = "home", ["USERPROFILE"] = "home",
        ["APPDATA"] = "config", ["LOCALAPPDATA"] = "data",
        ["XDG_CONFIG_HOME"] = "config", ["XDG_DATA_HOME"] = "data",
        ["XDG_CACHE_HOME"] = "cache", ["XDG_STATE_HOME"] = "state",
        ["OPENCODE_CONFIG_DIR"] = "opencode",
        ["TMPDIR"] = "tmp", ["TMP"] = "tmp", ["TEMP"] = "tmp"
    };

    /// <summary>
    /// 宿主环境透传白名单：PATH/PATHEXT/COMSPEC/SystemRoot/WINDIR 供进程运行——缺 PATHEXT 时
    /// 按名查找（如 python -> python.exe）失败，Windows PowerShell/where 表现为"命令不存在"。
    /// Node TLS 覆盖（NODE_TLS_REJECT_UNAUTHORIZED 跳过证书校验、NODE_EXTRA_CA_CERTS 追加
    /// 自签名 CA）仅在宿主显式设置时透传，用于自签名证书的模型端点；未设置不进入子进程环境。
    /// </summary>
    private static readonly string[] HostPassthroughVariables =
        ["PATH", "PATHEXT", "COMSPEC", "SystemRoot", "WINDIR", "NODE_TLS_REJECT_UNAUTHORIZED", "NODE_EXTRA_CA_CERTS"];

    /// <summary>Forward the host's explicit JavaScriptCore options and include them in the launch identity.</summary>
    private const string RuntimeTuningPrefix = "BUN_JSC_";

    /// <summary>
    /// 已提交会话和原生数据库的持久化身份。进程池另行核对输入模态。
    /// </summary>
    internal static string Identity(OpenCodeLaunchSpec launch, RuntimeInvocation invocation, IReadOnlyList<string> allowedNativeTools)
    {
        // Keep the original config shape for committed sessions and shared database paths.
        Dictionary<string, string> environment = SharedEnvironment(invocation, allowedNativeTools, legacyIdentity: true);
        StringBuilder identity = new();
        identity.Append(launch.FileName).Append('\0');
        identity.Append(JsonSerializer.Serialize(invocation.McpServers)).Append('\0');
        foreach (var server in invocation.McpServers ?? [])
            if (server.Credential is { } credential)
                identity.Append(server.Name).Append('\0').Append(credential.Header).Append('\0').Append(credential.Value).Append('\0');
        identity.Append(invocation.Profile.Runtime?.Id).Append('\0');
        foreach (string argument in launch.Arguments)
        {
            identity.Append(argument).Append('\0');
        }
        foreach (KeyValuePair<string, string> pair in environment.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            identity.Append(pair.Key).Append('=').Append(pair.Value).Append('\0');
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity.ToString())));
    }

    private static Dictionary<string, string> SharedEnvironment(
        RuntimeInvocation invocation, IReadOnlyList<string> allowedNativeTools, string? instructionsPath = null,
        bool legacyIdentity = false)
    {
        LlmConfig model = invocation.Profile.Model;
        string keyReference = Guid.NewGuid().ToString("N");
        int contextTokens = model.ContextTokens > 0 ? model.ContextTokens : 128000;
        string package = model.Format switch
        {
            ApiFormat.OpenAIChatCompletions => "@ai-sdk/openai-compatible",
            ApiFormat.OpenAIResponses => "@ai-sdk/openai",
            ApiFormat.AnthropicMessages => "@ai-sdk/anthropic",
            _ => throw new ArgumentOutOfRangeException(nameof(model.Format))
        };
        // 原生工具默认全拒绝：只放行平台桥工具（openagent_*）与按 Agent 配置
        // 透传的外部 MCP server 工具（harness 以 server 名作为工具名前缀）。
        JsonObject permission = new() { ["*"] = "deny", ["openagent_*"] = "allow" };
        // 权限通配与 ACP 注册使用相同的名称（含大小写与冲突后缀）。
        foreach (var server in AcpSessionMcp.MapForOpenCode(invocation.McpServers))
        {
            permission[server.Name + "_*"] = "allow";
            permission["mcp_" + server.Name + "_*"] = "allow";
        }
        // Denials must follow every wildcard allow. Use the exact same alias order as session/new.
        foreach ((string server, string tool) in AcpSessionMcp.OpenCodeDenials(invocation.McpServers))
        {
            permission[server + "_" + tool] = "deny";
            permission["mcp_" + server + "_" + tool] = "deny";
        }
        // Native tools remain opt-in. Managed skills are authorized by name even when the host enables the skill tool.
        foreach (string tool in allowedNativeTools)
        {
            permission[tool] = "allow";
        }
        if (invocation.Skills is { Count: > 0 } || permission.ContainsKey("skill"))
        {
            JsonObject skills = new() { ["*"] = "deny" };
            foreach (RuntimeSkill skill in invocation.Skills ?? [])
            {
                skills[skill.Name] = "allow";
            }
            permission["skill"] = skills;
        }
        JsonObject providerModel = new()
        {
            ["name"] = model.ModelId,
            ["limit"] = new JsonObject { ["context"] = contextTokens, ["output"] = Math.Max(1, Math.Min(16384, contextTokens / 4)) }
        };
        if (!legacyIdentity)
        {
            // OpenCode 1.x drops inline images unless the provider model declares image input.
            providerModel["modalities"] = new JsonObject
            {
                ["input"] = model.Modality == ModelModality.Multimodal
                    ? new JsonArray("text", "image")
                    : new JsonArray("text"),
                ["output"] = new JsonArray("text")
            };
        }
        JsonObject agent = new() { ["mode"] = "primary" };
        if (legacyIdentity) agent["prompt"] = invocation.Instructions;
        agent["temperature"] = model.Temperature;
        JsonObject config = new()
        {
            ["$schema"] = "https://opencode.ai/config.json",
            ["model"] = "openagent/" + model.ModelId,
            ["default_agent"] = "openagent",
            ["autoupdate"] = false,
            ["share"] = "disabled",
            ["snapshot"] = false,
            ["compaction"] = new JsonObject { ["auto"] = true },
            ["enabled_providers"] = new JsonArray("openagent"),
            ["permission"] = permission,
            ["agent"] = new JsonObject { ["openagent"] = agent },
            ["provider"] = new JsonObject
            {
                ["openagent"] = new JsonObject
                {
                    ["npm"] = package,
                    ["name"] = "OpenAgent selected model",
                    ["options"] = new JsonObject
                    {
                        ["baseURL"] = model.Endpoint,
                        ["apiKey"] = keyReference
                    },
                    ["models"] = new JsonObject
                    {
                        [model.ModelId] = providerModel
                    }
                }
            }
        };
        if (instructionsPath is not null)
        {
            config["instructions"] = new JsonArray(instructionsPath);
        }
        if ((invocation.Skills?.Count ?? 0) > 0)
        {
            // Explicit paths still work with project config discovery disabled; resolved per ACP cwd.
            config["skills"] = new JsonObject { ["paths"] = new JsonArray(".opencode/skills") };
        }
        // No database/cloud environment inheritance; filesystem config still requires a clean service identity.
        Dictionary<string, string> environment = [];
        foreach (string name in HostPassthroughVariables)
        {
            if (Environment.GetEnvironmentVariable(name) is { } value)
            {
                environment[name] = name == "PATH" ? FilterWindowsStoreAliases(value) : value;
            }
        }
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string name && entry.Value is string value && name.StartsWith(RuntimeTuningPrefix, StringComparison.Ordinal))
            {
                environment[name] = value;
            }
        }
        environment["OPENAGENT_MODEL_API_KEY"] = model.ApiKey;
        // OpenCode 在解析 JSON 之前展开 {file:...}/{env:...}。转义租户文本里的花括号，
        // 防止 Agent 指令/模型字段被当作宿主配置宏；只还原本轮随机占位的密钥引用。
        TextEncoderSettings characters = new(UnicodeRanges.All);
        characters.ForbidCharacters('{', '}');
        JsonSerializerOptions configJson = new()
        {
            Encoder = JavaScriptEncoder.Create(characters)
        };
        environment["OPENCODE_CONFIG_CONTENT"] = config.ToJsonString(configJson).Replace(
            JsonSerializer.Serialize(keyReference), JsonSerializer.Serialize("{env:OPENAGENT_MODEL_API_KEY}"), StringComparison.Ordinal);
        environment["OPENCODE_DISABLE_AUTOUPDATE"] = "true";
        environment["OPENCODE_DISABLE_SHARE"] = "true";
        environment["OPENCODE_DISABLE_PROJECT_CONFIG"] = "true";
        environment["OPENCODE_DISABLE_EXTERNAL_SKILLS"] = "true";
        environment["OPENCODE_DISABLE_CLAUDE_CODE"] = "true";
        environment["OPENCODE_DISABLE_DEFAULT_PLUGINS"] = "true";
        environment["OPENCODE_DISABLE_MODELS_FETCH"] = "true";
        environment["OPENCODE_DISABLE_LSP_DOWNLOAD"] = "true";
        return environment;
    }
}
