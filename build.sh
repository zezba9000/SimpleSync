#!/bin/sh
set -eu
if [ "$#" -gt 1 ]; then
    echo "Usage: $0 [all|win|mac|linux|runtime-id]" >&2
    exit 2
fi
root=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
exec dotnet msbuild "$root/build/Publish.proj" -nologo "-p:PlatformOrRid=${1:-all}"
