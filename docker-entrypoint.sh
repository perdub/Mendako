#!/bin/sh
set -e

PROFILE="$(printf '%s' "${MENDAKO_PROFILE:-balanced}" | tr '[:upper:]' '[:lower:]')"

case "$PROFILE" in
    performance|perf)
        DEFAULT_GC_SERVER=1
        DEFAULT_GC_DATAS=1
        DEFAULT_GC_CONSERVE=0
        DEFAULT_GC_RETAIN_VM=1
        DEFAULT_GC_HARD_LIMIT=0x40000000
        ;;
    low-memory|low_memory|lowmem|eco)
        DEFAULT_GC_SERVER=0
        DEFAULT_GC_DATAS=1
        DEFAULT_GC_CONSERVE=7
        DEFAULT_GC_RETAIN_VM=0
        DEFAULT_GC_HARD_LIMIT=0x18000000
        ;;
    balanced|*)
        if [ "$PROFILE" != "balanced" ] && [ -n "$PROFILE" ]; then
            echo "Warning: unknown MENDAKO_PROFILE '$MENDAKO_PROFILE', falling back to 'balanced'." >&2
        fi
        DEFAULT_GC_SERVER=1
        DEFAULT_GC_DATAS=1
        DEFAULT_GC_CONSERVE=3
        DEFAULT_GC_RETAIN_VM=0
        DEFAULT_GC_HARD_LIMIT=0x20000000
        ;;
esac

export DOTNET_gcServer="${DOTNET_gcServer:-$DEFAULT_GC_SERVER}"
export DOTNET_GCDynamicAdaptationMode="${DOTNET_GCDynamicAdaptationMode:-$DEFAULT_GC_DATAS}"
export DOTNET_GCConserveMemory="${DOTNET_GCConserveMemory:-$DEFAULT_GC_CONSERVE}"
export DOTNET_GCRetainVM="${DOTNET_GCRetainVM:-$DEFAULT_GC_RETAIN_VM}"
export DOTNET_GCHeapHardLimit="${DOTNET_GCHeapHardLimit:-$DEFAULT_GC_HARD_LIMIT}"
export DOTNET_TieredPGO="${DOTNET_TieredPGO:-1}"
export DOTNET_ReadyToRun="${DOTNET_ReadyToRun:-1}"

if [ "$(id -u)" = "0" ]; then
    mkdir -p /data /home/mendako/.aspnet/DataProtection-Keys
    chown -R mendako:mendako /data /home/mendako
    exec gosu mendako:mendako dotnet Mendako.dll "$@"
fi

exec dotnet Mendako.dll "$@"
