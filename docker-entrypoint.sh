#!/bin/sh
set -e
DATA="${Storage__DataPath:-/app/data}"
mkdir -p "$DATA"
chown -R "$APP_UID:$APP_UID" "$DATA"
export HOME=/home/app
exec setpriv --reuid="$APP_UID" --regid="$APP_UID" --clear-groups dotnet /app/SafetyElevators.Web.dll
