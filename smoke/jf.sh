#!/bin/bash
# Phase S helpers against the local Jellyfin spike container (127.0.0.1:18096).
JF=http://127.0.0.1:18096
AUTHHDR='MediaBrowser Client="mp-spike", Device="cli", DeviceId="mp-spike-cli", Version="0.0.1"'
jf() { # jf METHOD PATH [TOKEN] [JSON]
  local m=$1 p=$2 t=$3 b=$4 h="$AUTHHDR"
  [ -n "$t" ] && h="$AUTHHDR, Token=\"$t\""
  if [ -n "$b" ]; then curl -s -X "$m" "$JF$p" -H "Authorization: $h" -H 'Content-Type: application/json' -d "$b"
  else curl -s -X "$m" "$JF$p" -H "Authorization: $h"; fi
}
jfcode() { # like jf, prints only the HTTP status
  local m=$1 p=$2 t=$3 b=$4 h="$AUTHHDR"
  [ -n "$t" ] && h="$AUTHHDR, Token=\"$t\""
  curl -s -o /dev/null -w '%{http_code}' -X "$m" "$JF$p" -H "Authorization: $h" -H 'Content-Type: application/json' ${b:+-d "$b"}
}
login() { jf POST /Users/AuthenticateByName "" "{\"Username\":\"$1\",\"Pw\":\"$2\"}"; }
