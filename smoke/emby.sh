#!/bin/bash
# Phase S helpers against the local Emby spike container (127.0.0.1:18097).
EM=http://127.0.0.1:18097/emby
EAUTH='MediaBrowser Client="mp-spike", Device="cli", DeviceId="mp-spike-cli", Version="0.0.1"'
em() { local m=$1 p=$2 t=$3 b=$4 h="$EAUTH"; [ -n "$t" ] && h="$EAUTH, Token=\"$t\""
  if [ -n "$b" ]; then curl -s -X "$m" "$EM$p" -H "X-Emby-Authorization: $h" -H 'Content-Type: application/json' -d "$b"
  else curl -s -X "$m" "$EM$p" -H "X-Emby-Authorization: $h"; fi; }
emcode() { local m=$1 p=$2 t=$3 b=$4 h="$EAUTH"; [ -n "$t" ] && h="$EAUTH, Token=\"$t\""
  curl -s -o /dev/null -w '%{http_code}' -X "$m" "$EM$p" -H "X-Emby-Authorization: $h" -H 'Content-Type: application/json' ${b:+-d "$b"}; }
emlogin() { em POST /Users/AuthenticateByName "" "{\"Username\":\"$1\",\"Pw\":\"$2\"}"; }
