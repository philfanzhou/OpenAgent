"""Prepare a first ChannelWorker installation. No database writes or service changes."""
import hashlib
import json
import os
from pathlib import Path
import re
import secrets
import subprocess
from urllib.parse import urlsplit
from uuid import UUID, uuid4


ROOT = Path(__file__).resolve().parents[1]
APP = ROOT / 'deploy/openagent'
OUTPUT = ROOT / '.env.channelworker'
NAME = r'[a-zA-Z0-9_][a-zA-Z0-9_.:-]{0,127}'
DOMAIN = r'(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z0-9][a-z0-9-]{0,62}'


def checked(value, pattern, label):
    if not re.fullmatch(pattern, value):
        raise ValueError(f'{label} 格式不正确')
    return value


def https(value):
    # Only plain HTTPS URLs safe to copy literally between Compose env files.
    checked(value, r'https://[a-zA-Z0-9._:/~-]+', 'HTTPS URL')
    url = urlsplit(value)
    if not url.hostname or url.port == 0:
        raise ValueError('请填写有效的 HTTPS 地址')
    return value


def backend():
    # Let Compose parse quoting, interpolation and service overrides. Never print its output.
    result = subprocess.run(['docker', 'compose', '--env-file', '.env', '-f', 'docker-compose.yml',
                             'config', '--format', 'json'], cwd=APP, capture_output=True)
    if result.returncode:
        raise ValueError('请先配置 deploy/openagent 并检查 docker compose config --quiet')
    services = json.loads(result.stdout)['services']
    environments = [{k.lower().replace(':', '__'): v for k, v in services[s]['environment'].items()}
                    for s in ('router', 'engine')]

    def shared(key):
        a, b = (env.get(key.lower()) or '' for env in environments)
        if a != b:
            raise ValueError(f'Router 和 Engine 的 {key} 不一致')
        return a

    if shared('Authentication__Mode').lower() != 'jwtbearer':
        raise ValueError('请先启用 OpenAgent 的 JwtBearer 企业登录')
    issuer = https(shared('Authentication__Authority'))
    instance = checked(shared('AgentAccess__Instance') or uuid4().hex, NAME, 'AgentAccess__Instance')
    # Append instead of replacing a service or inheriting its additional domains.
    indexes = [int(m[1]) for env in environments for k in env
               if (m := re.match(r'agentaccess__services__(\d+)__', k))]
    return issuer, instance, max(indexes, default=-1) + 1


def main():
    if OUTPUT.exists() or (APP / '.env.channel').exists():
        raise ValueError('已有生成目录或 .env.channel，保留原配置和密钥。多实例或轮换请按文档手动配置。')
    issuer, instance, index = backend()
    print(f'复用 SSO 签发方 {issuer}。启用 RestrictServices 会限制其他服务密钥，部署前请核对已有规则。')
    tenant = checked(input('OpenAgent 租户 ID（tenant_id）: ').strip(), NAME, '租户')
    agent = checked(input('已配置模型的 Agent ID [default]: ').strip() or 'default', NAME, 'Agent')
    router = https(input('Worker 可访问的 Router HTTPS 地址: ').strip()).rstrip('/')
    graph_tenant = UUID(input('Microsoft 365 租户 ID (GUID): ').strip())
    client = UUID(input('Entra 应用客户端 ID (GUID): ').strip())
    account = checked(input('Teams 和邮件专用账号: ').strip().lower(), r'[a-z0-9._%+-]+@' + DOMAIN, '专用账号')
    domain = checked(input('允许的员工邮箱域名（不带 @）: ').strip().lower(), DOMAIN, '员工域名')

    actor = 'channel-' + uuid4().hex
    key = secrets.token_hex(32)
    digest = hashlib.sha256(key.encode()).hexdigest().upper()
    prefix = f'AgentAccess__Services__{index}__'
    os.umask(0o077)
    OUTPUT.mkdir(mode=0o700)
    (OUTPUT / 'openagent.env').write_text(f"""Authentication__EnableApiKey=true
AgentAccess__RestrictServices=true
AgentAccess__Instance={instance}
{prefix}Actor={actor}
{prefix}Tenant={tenant}
{prefix}Agent={agent}
{prefix}ChannelIssuer={issuer}
{prefix}ChannelDomains__0={domain}
""")
    (OUTPUT / 'register.sql').write_text(f"""INSERT INTO openagent.third_party_api_keys
    ("ApiKeyId","Name","KeyHash","UserId","TenantId","Scopes","Roles","Groups","IsEnabled","CreatedAt")
VALUES ('{actor}','ChannelWorker','{digest}','{actor}','{tenant}',
    'channel.sso agent.execute model.invoke conversation.read conversation.write file.read file.write',
    '', '', true, now());
""")
    (OUTPUT / '.env').write_text(f"""Graph__TenantId={graph_tenant}
Graph__ClientId={client}
Graph__Account={account}
OpenAgent__BaseUrl={router}
OpenAgent__AgentId={agent}
OpenAgent__EmployeeSso=true
OpenAgent__RestrictedService=true
OpenAgent__ExpectedTenantId={tenant}
OpenAgent__ExpectedUserId={actor}
OpenAgent__Auth__ApiKey={key}
Security__AllowedDomains__0={domain}
""")
    print('已生成 .env.channelworker/。仅 .env 含明文密钥，请安全交给 Worker。')
    print('核对 openagent.env 后复制到 deploy/openagent/.env.channel，升级两端并执行 register.sql。')
    print('尚未修改部署或数据库。详见 docs/integrations/delegated-access.md。')


if __name__ == '__main__':
    try:
        main()
    except (ValueError, OSError, EOFError) as error:
        raise SystemExit(f'生成失败，{error}') from None
