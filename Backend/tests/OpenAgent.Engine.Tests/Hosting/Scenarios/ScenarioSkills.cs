using System.IO.Compression;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Files;
using OpenAgent.Contracts.Skills;
using OpenAgent.Engine.Config;
using OpenAgent.Engine.Management.Skills;

namespace OpenAgent.Engine.Tests.Hosting;

/// <summary>
/// 场景用的 Skill 包：在内存里打成 zip，经平台真实的上传服务落盘并发布到租户目录，
/// 之后的缓存、物化与授权全部走生产代码。
/// </summary>
internal static class ScenarioSkills
{
    internal const string ReportSkill = "commission-report";

    /// <summary>报表 Skill 的说明：要求模型把工具输出原样交给附带脚本，由脚本完成计算。</summary>
    internal const string ReportSkillMarkdown = """
        ---
        name: commission-report
        description: Build the sales commission report CSV from order data and the tenant commission policy.
        ---
        # Commission report

        1. Call the orders tool to list the orders of the current tenant.
        2. Call the knowledge base tool to find the current commission policy.
        3. Run the bundled script and feed it a JSON object on stdin shaped as
           `{"orders": <orders tool output>, "policy": <knowledge base tool output>}`:

           python3 .opencode/skills/commission-report/scripts/report.py

        4. The script writes `outputs/commission_report.csv`. Publish that path with publish_files.
        """;

    /// <summary>
    /// 真实执行的计算脚本：从订单 JSON 读出每笔金额，从政策文本读出佣金比例，
    /// 逐笔计算佣金并输出 CSV。数值全部由脚本算出，模型与测试都不参与。
    /// </summary>
    internal const string ReportScript = """
        import csv, io, json, re, sys, pathlib

        payload = json.load(sys.stdin)
        orders = json.loads(payload["orders"])
        policy = payload["policy"] if isinstance(payload["policy"], str) else json.dumps(payload["policy"])
        match = re.search(r"(\d+(?:\.\d+)?)\s*%", policy)
        if not match or not orders:
            raise SystemExit("commission rate or orders are missing")
        rate = float(match.group(1)) / 100
        rows = [(str(o["customer"]), float(o["amount"])) for o in orders]
        buffer = io.StringIO()
        writer = csv.writer(buffer, lineterminator="\n")
        writer.writerow(["customer", "amount", "rate", "commission"])
        total = 0.0
        for customer, amount in rows:
            commission = round(amount * rate, 2)
            total += commission
            writer.writerow([customer, f"{amount:.2f}", f"{rate:.2f}", f"{commission:.2f}"])
        writer.writerow(["TOTAL", "", f"{rate:.2f}", f"{round(total, 2):.2f}"])
        target = pathlib.Path("outputs/commission_report.csv")
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(buffer.getvalue(), encoding="utf-8")
        print("commission report written:", len(rows), "orders")
        """;

    internal const string ReportTemplate = "customer,amount,rate,commission\n";

    /// <summary>打包一个 zip（SKILL.md 位于包根，附带 scripts/ 与 templates/ 文件）。</summary>
    internal static byte[] Zip(params (string Path, string Content)[] files)
    {
        using MemoryStream bytes = new();
        using (ZipArchive zip = new(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string path, string content) in files)
            {
                using StreamWriter writer = new(zip.CreateEntry(path).Open(), new UTF8Encoding(false));
                writer.Write(content);
            }
        }
        return bytes.ToArray();
    }

    internal static byte[] ReportPackage(string script = ReportScript) => Zip(
        ("SKILL.md", ReportSkillMarkdown),
        ("scripts/report.py", script),
        ("templates/report-template.csv", ReportTemplate));

    /// <summary>经平台真实上传服务发布 Skill 包，返回目录项。</summary>
    internal static async Task<SkillInstanceConfig> UploadAsync(ScenarioHost host, string tenantId, string userId, byte[] package,
        string fileName = "skill.zip")
    {
        SkillPackageManagementService service = new(
            host.Services.GetRequiredService<ConfigurationService>(),
            host.World.Objects,
            NullLogger<SkillPackageManagementService>.Instance,
            host.World.Skills,
            host.World.Agents);
        using MemoryStream stream = new(package, writable: false);
        return (await service.UploadAsync(tenantId, userId, fileName, "application/zip", stream, default)).Skill;
    }

    /// <summary>读取已发布包的存储索引（用于定位单个文件对象）。</summary>
    internal static async Task<SkillPackageStorageIndex> ReadIndexAsync(ScenarioHost host, SkillInstanceConfig skill)
    {
        return System.Text.Json.JsonSerializer.Deserialize<SkillPackageStorageIndex>(
            await host.World.Objects.ReadAsync(skill.ObjectKey!, default))!;
    }
}
