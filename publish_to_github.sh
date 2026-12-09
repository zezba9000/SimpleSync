#!/bin/sh
set -eu
root=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
exec "${SIMPLEUPDATE_PYTHON:-python3}" "$root/../SimpleUpdate/tools/publish.py" SimpleSync "$root" "$@"
