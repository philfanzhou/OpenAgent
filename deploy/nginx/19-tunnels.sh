#!/bin/sh
set -eu

# Only local tunnel deployments provision a second certificate.
output=/etc/nginx/conf.d/tunnels.conf
if [ -f /etc/nginx/tls-le/tls.crt ] || [ -f /etc/nginx/tls-le/tls.key ]; then
    envsubst '${OPENAGENT_NGINX_CLIENT_MAX_BODY_SIZE}' < /etc/nginx/tunnels.conf.template > "$output"
else
    rm -f "$output"
fi
