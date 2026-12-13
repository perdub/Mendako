#!/bin/sh
set -e

if [ "$(id -u)" = "0" ]; then
    mkdir -p /data /home/mendako/.aspnet/DataProtection-Keys
    chown -R mendako:mendako /data /home/mendako
    exec gosu mendako:mendako dotnet Mendako.dll "$@"
fi

exec dotnet Mendako.dll "$@"
