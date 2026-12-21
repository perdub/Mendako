#!/bin/sh
set -e

if [ "$(id -u)" = "0" ]; then
    mkdir -p /data /home/mendako/.aspnet/DataProtection-Keys
    chown -R mendako:mendako /data /home/mendako

    if command -v setpriv >/dev/null 2>&1; then
        CAPS=""
        for cap in net_bind_service net_admin net_raw; do
            if setpriv --reuid=10001 --regid=10001 --clear-groups --inh-caps="+$cap" --ambient-caps="+$cap" true 2>/dev/null; then
                CAPS="${CAPS:+$CAPS,}+$cap"
            fi
        done
        if [ -n "$CAPS" ]; then
            echo "[entrypoint] starting mendako (uid=10001) with ambient caps: $CAPS"
            exec setpriv --reuid=10001 --regid=10001 --clear-groups --inh-caps="$CAPS" --ambient-caps="$CAPS" dotnet Mendako.dll "$@"
        fi
    fi

    echo "[entrypoint] starting mendako via gosu without ambient caps"
    exec gosu mendako:mendako dotnet Mendako.dll "$@"
fi

exec dotnet Mendako.dll "$@"
