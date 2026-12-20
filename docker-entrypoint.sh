#!/bin/sh
set -e

if [ -n "${NEW_RELIC_LICENSE_KEY:-}" ] && [ -z "${CORECLR_ENABLE_PROFILING:-}" ]; then
    export CORECLR_ENABLE_PROFILING=1
fi

NR_LOG_DIR="${NEWRELIC_LOG_DIRECTORY:-/tmp/newrelic-logs}"

if [ "$(id -u)" = "0" ]; then
    mkdir -p /data /home/mendako/.aspnet/DataProtection-Keys "$NR_LOG_DIR"
    chown -R mendako:mendako /data /home/mendako "$NR_LOG_DIR"
    exec gosu mendako:mendako dotnet Mendako.dll "$@"
fi

mkdir -p "$NR_LOG_DIR"
exec dotnet Mendako.dll "$@"
