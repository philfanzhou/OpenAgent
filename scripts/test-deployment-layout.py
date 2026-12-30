"""Compose layout checks; OPENAGENT_TEST_NGINX=1 additionally runs isolated Docker checks."""
import hashlib
import json
import os
from pathlib import Path
import runpy
import socket
import ssl
import subprocess
import time
import unittest
import urllib.error
import urllib.request
import uuid

_helpers = runpy.run_path(str(Path(__file__).with_name('test-deployment-scripts.py')))
DeploymentFixture = _helpers['DeploymentFixture']
REAL_DOCKER = _helpers['REAL_DOCKER']
clean_environment = _helpers['clean_environment']


class KeycloakRealmTests(unittest.TestCase):
    def test_chat_tenant_claim_uses_user_attribute_without_fallback(self):
        path = Path(__file__).resolve().parents[1] / 'deploy/infrastructure/keycloak/openagent-realm.json'
        realm = json.loads(path.read_text())
        chat = next(client for client in realm['clients'] if client['clientId'] == 'openagent-chat')
        mapper, = [m for m in chat['protocolMappers'] if m['config'].get('claim.name') == 'tenant_id']
        self.assertEqual(mapper['protocolMapper'], 'oidc-usermodel-attribute-mapper')
        self.assertEqual(mapper['config']['user.attribute'], 'tenant_id')
        self.assertEqual(mapper['config']['access.token.claim'], 'true')
        self.assertEqual(mapper['config']['multivalued'], 'false')
        self.assertNotIn('claim.value', mapper['config'])


@unittest.skipUnless(REAL_DOCKER, 'requires Docker Compose CLI')
class DeploymentLayoutTests(DeploymentFixture):
    def channel_setup(self, tenant='work', router='https://router.example:8082', *, fixed_token=None):
        inputs = [tenant, '', router, str(uuid.uuid4()), str(uuid.uuid4()), 'ai@corp.example', 'CORP.EXAMPLE']
        command = ['python3']
        if fixed_token is not None:
            command.extend(['-c', '''
import runpy, sys
from unittest.mock import patch
with patch('secrets.token_hex', return_value=sys.argv[1]) as generate:
    runpy.run_path(sys.argv[2], run_name='__main__')
    generate.assert_called_once_with(32)
''', fixed_token])
        command.append(str(self.checkout / 'scripts/setup-channelworker.py'))
        return subprocess.run(command,
                              input='\n'.join(inputs) + '\n', capture_output=True, text=True, env=clean_environment())

    def test_channel_registration_matches_api_key_lookup(self):
        # Fixed test vector for the API key lookup used by EfThirdPartyApiKeyIdentityResolver.
        token = bytes(range(32)).hex()
        run = self.channel_setup(fixed_token=token)
        self.assertEqual(run.returncode, 0, run.stderr)
        bundle = self.checkout / '.env.channelworker'
        self.assertIn(f'OpenAgent__Auth__ApiKey={token}\n', (bundle / '.env').read_text())
        digest = hashlib.sha256(token.encode()).hexdigest().upper()
        self.assertIn(f"'ChannelWorker','{digest}',", (bundle / 'register.sql').read_text())

    def test_channel_setup_shares_only_the_policy_and_preserves_existing_services(self):
        with self.env_file.open('a') as stream:
            stream.write('\nAgentAccess__Instance=west\nAgentAccess__Services__0__Actor=existing\n')
        original = self.env_file.read_bytes()
        run = self.channel_setup()
        self.assertEqual(run.returncode, 0, run.stderr)
        bundle = self.checkout / '.env.channelworker'
        worker = bundle / '.env'
        self.assertEqual(worker.stat().st_mode & 0o777, 0o600)
        config = dict(line.split('=', 1) for line in worker.read_text().splitlines())
        key = config['OpenAgent__Auth__ApiKey']
        sql = (bundle / 'register.sql').read_text()
        policy = (bundle / 'openagent.env').read_text()
        self.assertNotIn(key, run.stdout + run.stderr + sql + policy)
        self.assertTrue(all(line.startswith('AgentAccess__') for line in policy.splitlines()))
        self.assertRegex(key, r'^[0-9a-f]{64}$')
        self.assertIn(config['OpenAgent__ExpectedUserId'], sql)
        self.assertIn('channel.sso agent.execute model.invoke', sql)
        self.assertEqual(config['Security__AllowedDomains__0'], 'corp.example')
        self.assertEqual(self.env_file.read_bytes(), original)
        self.assertNotEqual(self.channel_setup().returncode, 0)
        self.assertIn(key, worker.read_text())
        self.env_file.with_name('.env.channel').write_text(policy)
        services = self.config('openagent')['services']
        for service in ('router', 'engine'):
            env = services[service]['environment']
            self.assertEqual(env['AgentAccess__Instance'], 'west')
            self.assertEqual(env['AgentAccess__Services__0__Actor'], 'existing')
            self.assertEqual(env['AgentAccess__RestrictServices'], 'true')
            for name, value in [('Agent', config['OpenAgent__AgentId']), ('Tenant', 'work'),
                                ('Actor', config['OpenAgent__ExpectedUserId']), ('ChannelDomains__0', 'corp.example'),
                                ('ChannelIssuer', env['Authentication__Authority'])]:
                self.assertEqual(env['AgentAccess__Services__1__' + name], value)
        self.assertNotIn('AgentAccess__RestrictServices', services['chat']['environment'])

    def test_channel_setup_rejects_unsafe_input_and_mismatched_issuers(self):
        self.assertNotEqual(self.channel_setup(tenant="team'").returncode, 0)
        self.assertNotEqual(self.channel_setup(router='http://router.example').returncode, 0)
        with (self.tmp / 'openagent/router/.env').open('a') as stream:
            stream.write('\nAuthentication__Authority=https://other.example\n')
        self.assertNotEqual(self.channel_setup().returncode, 0)
        self.assertFalse((self.checkout / '.env.channelworker').exists())

    def test_curl_probes_exit_before_docker_kills_the_exec(self):
        # A timed-out exec can leave a .pid file in /run/containerd on affected hosts.
        def services(path):
            return json.loads(subprocess.check_output([
                REAL_DOCKER, 'compose', '--env-file', os.devnull, '--profile', '*',
                '-f', str(path), 'config', '--format', 'json'],
                env={**clean_environment(), 'OPENAGENT_POSTGRES_PASSWORD': 'test',
                     'OPENAGENT_REDIS_PASSWORD': 'test', 'OPENAGENT_S3_ACCESS_KEY': 'test',
                     'OPENAGENT_S3_SECRET_KEY': 'test'}))['services']

        infra = services(self.tmp / 'infrastructure/docker-compose.yml')
        load = services(_helpers['ROOT'] / 'tools/loadtest/compose/loadtest.compose.yml')
        app = self.config('openagent')['services']
        preview = services(self.tmp / 'openagent/preview.compose.yml')
        minio = infra['minio']['healthcheck']
        self.assertEqual(minio, load['minio']['healthcheck'])
        self.assertEqual(infra['minio-init']['depends_on']['minio']['condition'], 'service_healthy')
        mode, script = minio['test']
        self.assertEqual(mode, 'CMD-SHELL')
        self.assertEqual(script.count('curl -q '), 2)
        self.assertNotIn('mc ready', script)
        self.assertEqual(load['engine2']['healthcheck'], app['engine']['healthcheck'])
        for service in ('engine', 'router'):
            probe = app[service]['healthcheck']
            self.assertEqual(probe, preview[service]['healthcheck'])
            self.assertEqual(probe, load[service]['healthcheck'])
            cmd = probe['test']
            self.assertEqual(cmd[:3], ['CMD', 'curl', '-q'])
            self.assertLess(float(cmd[cmd.index('--max-time') + 1]), float(probe['timeout'][:-1]))

        # Complete the TCP handshake but never reply to TLS or HTTP. Even a local
        # curlrc that requests retries must not extend the probe past its budget.
        (self.tmp / '.curlrc').write_text('retry = 5\nretry-delay = 3\n')
        with socket.create_server(('127.0.0.1', 0)) as listener:
            script = script.replace('$$', '$').replace(':9000/', f':{listener.getsockname()[1]}/')
            result = subprocess.run(['sh', '-c', script], capture_output=True, text=True,
                                    env={**clean_environment(), 'CURL_HOME': str(self.tmp)},
                                    timeout=float(minio['timeout'][:-1]) - 1)
        self.assertEqual(result.returncode, 1, result.stderr)
        self.assertIn('https=000 http=000', result.stdout)

    def test_names_and_images_ignore_old_environment_overrides(self):
        overrides = {name: 'ignored-override' for name in (
            'OPENAGENT_COMPOSE_PROJECT', 'OPENAGENT_NGINX_PROJECT', 'OPENAGENT_NGINX_NETWORK',
            'OPENAGENT_APP_NETWORK', 'OPENAGENT_INFRA_NETWORK', 'OPENAGENT_ENGINE_IMAGE',
            'OPENAGENT_ROUTER_IMAGE', 'OPENAGENT_CHAT_IMAGE', 'OPENAGENT_NGINX_IMAGE')}
        app, nginx = self.config('openagent', overrides), self.config('nginx', overrides)
        self.assertEqual((app['name'], nginx['name']), ('openagent-app', 'openagent-nginx'))
        self.assertEqual(app['networks']['openagent']['name'], 'openagent')
        self.assertEqual(nginx['networks']['openagent']['name'], 'openagent')
        self.assertEqual(app['networks']['infrastructure']['name'], 'openagent-infrastructure')
        for name in ('engine', 'router'):
            self.assertEqual(app['services'][name]['image'], 'ghcr.io/philfanzhou/openagent-' + name + ':latest')
        self.assertEqual(app['services']['chat']['image'], 'ghcr.io/philfanzhou/openagent.chat:latest')
        for service in app['services'].values():
            self.assertNotIn('build', service)
        self.assertEqual(nginx['services']['nginx']['image'], 'nginx:latest')

    def test_shared_configuration_and_secret_scoping(self):
        services = self.config('openagent')['services']
        engine, router = [services[name]['environment'] for name in ('engine', 'router')]
        self.assertEqual(set(services), {'engine', 'router', 'chat'})
        for key in ('ASPNETCORE_ENVIRONMENT', 'ConnectionStrings__Redis', 'Authentication__Authority',
                    'Authentication__Audience', 'Authentication__ClientId'):
            self.assertEqual(engine[key], router[key])
        self.assertIn('Password=test-postgres-$literal#value', engine['ConnectionStrings__OpenAgentDatabase'])
        self.assertEqual(engine['Authentication__Mode'], 'JwtBearer')
        for service in (engine, router):
            self.assertNotIn('Authentication__MetadataAddress', service)
        self.assertNotIn('RouterSettings__IntentRecognition__TimeoutMs', router)
        self.assertNotIn('Cors__AllowedOrigins__0', engine)
        self.assertNotIn('ConnectionStrings__OpenAgentDatabase', router)
        self.assertNotIn('FileAssets__ObjectStorage__SecretKey', router)
        self.assertEqual(services['chat']['environment'], {
            'OPENAGENT_ALLOW_INSECURE_TLS': 'false',
            'OPENAGENT_CHAT_PUBLIC_ORIGIN': 'https://localhost:8081',
            'OPENAGENT_CHAT_ROUTER_URL': 'http://router:5001',
            'OPENAGENT_CHAT_AUTH_MODE': 'JwtBearer',
            'OPENAGENT_CHAT_OIDC_AUTO_LOGIN': 'true',
            'OPENAGENT_CHAT_OIDC_ISSUER': router['Authentication__Authority'],
            'OPENAGENT_CHAT_OIDC_CLIENT_ID': router['Authentication__ClientId'],
        })
        self.assertFalse(any('SECRET' in key or 'PASSWORD' in key for key in self.config('nginx')['services']['nginx']['environment']))

    def test_runtime_overrides_remain_supported(self):
        with (self.tmp / 'openagent/.env').open('a') as stream:
            stream.write('\nOPENAGENT_ALLOW_INSECURE_TLS=true\nOpenTelemetry__OtlpEndpoint=http://collector:4317\nCors__AllowedOrigins__0=https://review.example\nAuthentication__Authority=https://sso.example/realms/openagent\nAuthentication__MetadataAddress=https://internal.example/discovery\nAuthentication__ClientId=custom\nCors__AllowedOrigins__1=https://second.example\n')
        with (self.tmp / 'openagent/engine/.env').open('a') as stream:
            stream.write('\nOpenTelemetry__ServiceName=custom-engine\n')
        with (self.tmp / 'openagent/chat/.env').open('a') as stream:
            stream.write('\nOPENAGENT_CHAT_OIDC_AUTO_LOGIN=false\n')
        app = self.config('openagent')
        chat = app['services']['chat']['environment']
        self.assertEqual(chat['OPENAGENT_CHAT_OIDC_ISSUER'], 'https://sso.example/realms/openagent')
        self.assertEqual(chat['OPENAGENT_CHAT_OIDC_CLIENT_ID'], 'custom')
        for service in app['services'].values():
            self.assertEqual(service['environment']['OPENAGENT_ALLOW_INSECURE_TLS'], 'true')
        self.assertNotIn('Cors__AllowedOrigins__1', chat)
        # An obsolete toggle in an existing Chat env file must not disable the deployment default.
        self.assertEqual(chat['OPENAGENT_CHAT_OIDC_AUTO_LOGIN'], 'true')
        for name in ('engine', 'router'):
            env = app['services'][name]['environment']
            self.assertEqual(env['Authentication__ClientId'], chat['OPENAGENT_CHAT_OIDC_CLIENT_ID'])
            self.assertEqual(env['Authentication__MetadataAddress'], 'https://internal.example/discovery')
            self.assertEqual(env['Cors__AllowedOrigins__0'], 'https://review.example')
            self.assertEqual(env['Cors__AllowedOrigins__1'], 'https://second.example')
            self.assertEqual(env['Authentication__Authority'], 'https://sso.example/realms/openagent')
            self.assertEqual(env['OpenTelemetry__OtlpEndpoint'], 'http://collector:4317')
        self.assertNotIn('OpenTelemetry__ServiceName', app['services']['router']['environment'])

    def test_chat_reads_selected_shared_settings_without_a_private_file(self):
        (self.tmp / 'openagent/chat/.env').unlink()
        settings = {
            'OPENAGENT_CHAT_PUBLIC_ORIGIN': 'https://chat.example:8443',
            'OPENAGENT_CHAT_OIDC_SCOPES': 'openid profile',
            'OPENAGENT_CHAT_OIDC_AUTO_LOGIN': 'false',
            'OPENAGENT_CHAT_OIDC_LOGOUT_HINT': 'true',
            'OPENAGENT_CHAT_OIDC_REQUIRE_RESPONSE_ISSUER': 'true',
            'OPENAGENT_CHAT_OIDC_REQUIRED_ROLE': 'staff',
            'OPENAGENT_CHAT_LOGIN_FLOW_CAPACITY': '800',
            'OPENAGENT_CHAT_LOGIN_MODE': 'Inline',
            'OPENAGENT_CHAT_EMBEDDED_BASE_URL': 'https://identity.internal',
            'OPENAGENT_CHAT_GRANT_DIRECTORY': '/home/app/grants',
            'OPENAGENT_CHAT_GRANT_KEY': 'test-only',
            'OPENAGENT_CHAT_OIDC_CLIENT_SECRET': 'test-chat-$literal#value',
        }
        with self.env_file.open('a') as stream:
            stream.write('\n' + ''.join(f"{key}='{value}'\n" for key, value in settings.items()))
            stream.write('Authentication__BasicAdminPassword=backend-only\nOPENAGENT_CHAT_UNKNOWN=ignored\n')
        services = self.config('openagent')['services']
        chat = services['chat']['environment']
        self.assertEqual({key: chat[key] for key in settings}, settings)
        for key in ('Authentication__BasicAdminPassword', 'ConnectionStrings__Redis', 'OPENAGENT_CHAT_UNKNOWN'):
            self.assertNotIn(key, chat)
        for name in ('engine', 'router'):
            self.assertFalse(services[name]['environment'].get('OPENAGENT_CHAT_OIDC_CLIENT_SECRET'))
            self.assertFalse(services[name]['environment'].get('OPENAGENT_CHAT_GRANT_KEY'))

    def test_chat_private_overrides_and_legacy_origin_are_preserved(self):
        private = self.tmp / 'openagent/chat/.env'
        private.write_text('OPENAGENT_CHAT_PUBLIC_ORIGIN=https://private.example\n'
                           'OPENAGENT_CHAT_OIDC_CLIENT_SECRET=private-secret\n')
        for legacy in (False, True):
            if legacy:
                self.env_file.write_text('\n'.join(line for line in self.env_file.read_text().splitlines()
                                                    if not line.startswith('OPENAGENT_CHAT_PUBLIC_ORIGIN=')))
            services = self.config('openagent')['services']
            chat = services['chat']['environment']
            self.assertEqual(chat['OPENAGENT_CHAT_PUBLIC_ORIGIN'], 'https://private.example')
            self.assertEqual(chat['OPENAGENT_CHAT_OIDC_CLIENT_SECRET'], 'private-secret')
            for name in ('engine', 'router'):
                self.assertFalse(services[name]['environment'].get('OPENAGENT_CHAT_OIDC_CLIENT_SECRET'))

    def test_network_owner_and_data_volume_are_stable(self):
        app, nginx = self.config('openagent'), self.config('nginx')
        self.assertTrue(app['networks']['openagent']['external'])
        self.assertFalse(nginx['networks']['openagent'].get('external', False))
        self.assertEqual(app['volumes']['engine-data-protection']['name'], 'openagent-app_engine-data-protection')
        mount = app['services']['engine']['volumes'][0]
        self.assertEqual(mount['target'], '/home/app/.aspnet/DataProtection-Keys')
        self.assertTrue(any(volume['source'] == 'engine-sessions' and volume['target'] == '/home/app/openagent-sessions'
                            for volume in app['services']['engine']['volumes']))
        nginx_service = nginx['services']['nginx']
        self.assertEqual(nginx_service['volumes'][1]['source'], str(self.tmp / 'nginx/certs'))
        changed = self.config('nginx', {'OPENAGENT_CHAT_PORT': '18081', 'OPENAGENT_ROUTER_PORT': '18082',
                                         'OPENAGENT_ENGINE_PORT': '18083'})['services']['nginx']
        self.assertEqual({(port['target'], str(port['published'])) for port in changed['ports']},
                         {(8081, '18081'), (8082, '18082'), (8083, '18083')})
        self.assertNotIn('extra_hosts', nginx_service)
        self.assertEqual({v['target'] for v in nginx_service['volumes']},
                         {'/etc/nginx/templates/default.conf.template', '/etc/nginx/tls', '/etc/nginx/maintenance'})
        self.assertNotIn('depends_on', nginx_service)
        self.assertFalse(any(service.get('ports') for service in app['services'].values()))

    def test_storage_values_are_configured_directly_without_aliases(self):
        with (self.tmp / 'openagent/engine/.env').open('a') as stream:
            stream.write('\nFileAssets__ObjectStorage__ServiceUrl=https://objects.example\n')
        app = self.config('openagent', {'OPENAGENT_S3_SERVICE_URL': 'https://ignored.example'})
        self.assertEqual(app['services']['engine']['environment']['FileAssets__ObjectStorage__ServiceUrl'],
                         'https://objects.example')
        self.assertNotIn('OPENAGENT_S3_SERVICE_URL', app['services']['engine']['environment'])

    def test_audit_and_intent_credentials_remain_scoped(self):
        audit = {
            'OTEL_EXPORTER_OTLP_ENDPOINT': 'https://collector.example',
            'OTEL_EXPORTER_OTLP_HEADERS': 'Authorization=Bearer-collector-token',
            'OTEL_EXPORTER_OTLP_PROTOCOL': 'http/protobuf',
            'OTEL_EXPORTER_OTLP_TRACES_ENDPOINT': 'https://audit.example',
            'OTEL_EXPORTER_OTLP_TRACES_HEADERS': 'Authorization=Bearer-test-token',
            'OpenTelemetry__OtlpEndpoint': 'http://collector:4317',
        }
        with (self.tmp / 'openagent/.env').open('a') as stream:
            stream.write('\n' + ''.join(f'{key}={value}\n' for key, value in audit.items()))
        with (self.tmp / 'openagent/router/.env').open('a') as stream:
            stream.write('\nOPENAGENT_INTERN_DECISION_API_KEY=intent-test-token\n')
        app = self.config('openagent')['services']
        for key, value in audit.items():
            for name in ('engine', 'router'):
                self.assertEqual(app[name]['environment'][key], value)
            self.assertNotIn(key, app['chat']['environment'])
        self.assertNotIn('OPENAGENT_INTERN_DECISION_API_KEY', app['engine']['environment'])
        self.assertEqual(app['router']['environment']['OPENAGENT_INTERN_DECISION_API_KEY'], 'intent-test-token')

    def test_chat_uses_backend_mode_without_receiving_password(self):
        with self.env_file.open('a') as stream:
            stream.write('\nAuthentication__Mode=Basic\nAuthentication__BasicPassword=test-only\n')
        services = self.config('openagent')['services']
        chat = services['chat']['environment']
        self.assertEqual(chat['OPENAGENT_CHAT_AUTH_MODE'], 'Basic')
        self.assertEqual(chat['OPENAGENT_CHAT_AUTH_MODE'], services['router']['environment']['Authentication__Mode'])
        self.assertNotIn('Authentication__BasicPassword', chat)

    def test_preview_uses_oidc_and_allocated_port(self):
        app = self.tmp / 'openagent'
        env = {**clean_environment(), 'OPENAGENT_REDIS_PASSWORD': 'test', 'PREVIEW_CHAT_PORT': '8129',
               'OPENAGENT_CHAT_OIDC_SCOPES': 'openid email',
               'Authentication__ClientId': 'preview-client', 'OPENAGENT_ALLOW_INSECURE_TLS': 'true'}
        services = json.loads(subprocess.check_output([
            REAL_DOCKER, 'compose', '--env-file', str(app / '.env.example'),
            '-f', str(app / 'preview.compose.yml'), 'config', '--format', 'json'], env=env))['services']
        self.assertEqual(services['chat']['image'], self.config('openagent')['services']['chat']['image'])
        chat = services['chat']['environment']
        self.assertEqual(chat['OPENAGENT_CHAT_PUBLIC_ORIGIN'], 'http://localhost:8129')
        self.assertEqual(chat['OPENAGENT_CHAT_ROUTER_URL'], 'http://router:5001')
        self.assertEqual(chat['OPENAGENT_CHAT_OIDC_CLIENT_ID'], 'preview-client')
        self.assertEqual(chat['OPENAGENT_CHAT_OIDC_SCOPES'], 'openid email')
        self.assertNotIn('OPENAGENT_REDIS_PASSWORD', chat)
        for service in services.values():
            self.assertEqual(service['environment']['OPENAGENT_ALLOW_INSECURE_TLS'], 'true')
        self.assertEqual(chat['OPENAGENT_CHAT_OIDC_AUTO_LOGIN'], 'true')
        for name in ('engine', 'router'):
            service = services[name]['environment']
            self.assertEqual(service['Authentication__Mode'], 'JwtBearer')
            self.assertEqual(service['Authentication__AllowDevelopmentAnonymous'], 'false')
            self.assertEqual(service['Authentication__Authority'], chat['OPENAGENT_CHAT_OIDC_ISSUER'])
            self.assertEqual(service['Authentication__ClientId'], chat['OPENAGENT_CHAT_OIDC_CLIENT_ID'])
            self.assertFalse(any(key.startswith('OPENAGENT_CHAT_') for key in service))


BACKEND = '''import http.server, os, threading, time
class Handler(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        self.send_response(200)
        self.send_header('Content-Type', 'text/event-stream' if self.path == '/stream' else 'text/plain')
        self.end_headers()
        if self.path == '/stream':
            self.wfile.write(b'data: first\\n\\n')
            self.wfile.flush()
            time.sleep(2)
            self.wfile.write(b'data: second\\n\\n')
        else:
            self.wfile.write(os.environ['RESPONSE'].encode())
    def log_message(self, *args): pass
for port in (8080, 5001, 5208):
    threading.Thread(target=http.server.ThreadingHTTPServer(('0.0.0.0', port), Handler).serve_forever, daemon=True).start()
threading.Event().wait()
'''


@unittest.skipUnless(os.environ.get('OPENAGENT_TEST_NGINX') == '1', 'set OPENAGENT_TEST_NGINX=1 for Docker smoke tests')
class NginxDeploymentTests(DeploymentFixture):
    def docker(self, *args):
        return subprocess.check_output([REAL_DOCKER, *args], text=True, stderr=subprocess.STDOUT).strip()

    def setUp(self):
        super().setUp()
        self.env_file = self.tmp / 'nginx/.env'
        self.prefix = 'openagent-nginx-test-' + uuid.uuid4().hex[:10]
        self.network = self.prefix
        self.containers = []
        self.addCleanup(self.cleanup_docker)
        # Namespace only the disposable fixture; production names remain fixed.
        compose = self.tmp / 'nginx/docker-compose.yml'
        compose.write_text(compose.read_text().replace('name: openagent-nginx', 'name: ' + self.prefix)
                           .replace('    name: openagent\n', '    name: ' + self.network + '\n'))
        sockets = [socket.socket() for _ in range(3)]
        try:
            for item in sockets:
                item.bind(('127.0.0.1', 0))
            self.ports = [item.getsockname()[1] for item in sockets]
        finally:
            for item in sockets:
                item.close()
        with self.env_file.open('a') as env_file:
            for name, port in zip(('CHAT', 'ROUTER', 'ENGINE'), self.ports):
                env_file.write(f'\nOPENAGENT_{name}_PORT={port}\n')
        subprocess.run(['openssl', 'req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-days', '1',
                        '-subj', '/CN=localhost', '-keyout', str(self.tmp / 'nginx/certs/tls.key'),
                        '-out', str(self.tmp / 'nginx/certs/tls.crt')], check=True, capture_output=True)
        self.docker('compose', '--project-name', self.prefix, '--env-file', str(self.env_file),
                    '--file', str(compose), 'up', '--detach', '--pull', 'never', '--wait')
        self.nginx = self.prefix + '-nginx-1'
        self.containers.append(self.nginx)
        self.assertEqual(self.docker('inspect', '-f', '{{.Config.Image}}', self.nginx), 'nginx:latest')
        self.docker('exec', self.nginx, 'nginx', '-t')
        self.context = ssl._create_unverified_context()

    def cleanup_docker(self):
        # Query the isolated project as well, so a partially failed startup is cleaned up.
        names = list(self.containers)
        names.extend(self.docker('ps', '-aq', '--filter', f'label=com.docker.compose.project={self.prefix}').split())
        if names:
            subprocess.run(['docker', 'rm', '-f', *names], capture_output=True)
        subprocess.run(['docker', 'network', 'rm', self.network], capture_output=True)

    def request(self, port, path='/'):
        return urllib.request.urlopen(f'https://127.0.0.1:{port}{path}', context=self.context, timeout=4)

    def wait_for_body(self, expected):
        deadline = time.monotonic() + 30
        last_error = None
        while time.monotonic() < deadline:
            try:
                for port in self.ports:
                    with self.request(port) as response:
                        if response.read().decode() != expected:
                            break
                else:
                    return
            except (OSError, urllib.error.URLError) as error:
                last_error = str(error)
                if isinstance(error, urllib.error.HTTPError):
                    error.close()
            time.sleep(0.25)
        self.fail(f'Proxy did not recover: {last_error}')

    def start_backend(self, response):
        name = self.prefix + '-backend'
        self.docker('run', '-d', '--name', name, '--network', self.network,
                    '--network-alias', 'chat', '--network-alias', 'router', '--network-alias', 'engine',
                    '-e', 'RESPONSE=' + response, 'python:3.12-alpine', 'python', '-u', '-c', BACKEND)
        if name not in self.containers:
            self.containers.append(name)
        return name

    def test_missing_upstreams_recreation_and_streaming(self):
        self.assertEqual(self.docker('inspect', '-f', '{{.State.Running}}', self.nginx), 'true')
        for port in self.ports:
            with self.assertRaises(urllib.error.HTTPError) as result:
                self.request(port)
            self.assertEqual(result.exception.code, 502)
            result.exception.close()
        with self.assertRaises(urllib.error.HTTPError) as result:
            self.request(self.ports[0], '/auth/callback?code=failed-private-code')
        self.assertEqual(result.exception.code, 502)
        result.exception.close()
        backend = self.start_backend('first-instance')
        self.wait_for_body('first-instance')
        with self.request(self.ports[0], '/api/v1/share/private-share-id?token=private-query') as response:
            self.assertEqual(response.read(), b'first-instance')
        with self.request(self.ports[0], '/auth/callback?code=private-code') as response:
            self.assertEqual(response.read(), b'first-instance')
        logs = self.docker('logs', self.nginx)
        self.assertNotIn('/auth/callback', logs)
        self.assertNotIn('private-code', logs)
        self.assertIn('/api/v1/share/[redacted]', logs)
        self.assertNotIn('private-share-id', logs)
        self.assertNotIn('private-query', logs)
        # Verify streaming on the Router entry, not just a buffered completed response.
        started = time.monotonic()
        with self.request(self.ports[1], '/stream') as stream:
            self.assertEqual(stream.readline(), b'data: first\n')
            self.assertLess(time.monotonic() - started, 1.5)
            self.assertIn(b'data: second', stream.read())
        original_ip = self.docker('inspect', '-f', '{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}', backend)
        self.docker('rm', '-f', backend)
        # Occupy the old address, ensuring the replacement backend has a different IP.
        blocker = self.prefix + '-blocker'
        self.containers.append(blocker)
        self.docker('run', '-d', '--name', blocker, '--network', self.network,
                    '--ip', original_ip, 'alpine:3', 'sleep', '60')
        self.start_backend('replacement-instance')
        replacement_ip = self.docker('inspect', '-f', '{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}', backend)
        self.assertNotEqual(original_ip, replacement_ip)
        self.wait_for_body('replacement-instance')
        self.assertEqual(self.docker('inspect', '-f', '{{.RestartCount}}', self.nginx), '0')

    def test_nginx_owns_network_and_application_down_preserves_it(self):
        owner_format = '{{index .Labels "com.docker.compose.project"}}/{{index .Labels "com.docker.compose.network"}}'
        self.assertEqual(self.docker('network', 'inspect', self.network, '--format', owner_format),
                         self.prefix + '/openagent')
        compose = self.tmp / 'application.compose.yml'
        compose.write_text(f"""services:
  probe:
    image: alpine:3
    command: [sleep, '60']
    networks: [entrypoint]
networks:
  entrypoint:
    external: true
    name: {self.network}
""")
        project = self.prefix + '-app'
        self.containers.append(project + '-probe-1')
        args = ('compose', '--project-name', project, '--file', str(compose))
        self.docker(*args, 'up', '--detach', '--pull', 'never')
        self.docker(*args, 'down')
        self.assertEqual(self.docker('network', 'inspect', self.network, '--format', owner_format),
                         self.prefix + '/openagent')
        self.assertEqual(self.docker('inspect', '-f', '{{.State.Running}}', self.nginx), 'true')

    def test_env_file_preserves_literal_dollar_signs_at_runtime(self):
        # config --format json escapes dollars; the actual container value must not double them.
        self.addCleanup(subprocess.run, ['docker', 'network', 'rm', self.prefix + '-literal_default'], capture_output=True)
        compose = self.tmp / 'literal.compose.yml'
        compose.write_text('''services:
  probe:
    image: alpine:3
    env_file:
      - ./openagent/engine/.env
    command: [printenv, FileAssets__ObjectStorage__SecretKey]
''')
        output = self.docker('compose', '--project-name', self.prefix + '-literal', '--env-file',
                             str(self.env_file), '--file', str(compose), 'run', '--rm', '--no-deps',
                             'probe')
        self.assertIn('test-s3-$literal#value', output)
        self.assertNotIn('test-s3-$$literal', output)
        self.docker('compose', '--project-name', self.prefix + '-literal', '--env-file',
                    str(self.env_file), '--file', str(compose), 'down')


if __name__ == '__main__':
    unittest.main()
