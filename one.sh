w=$(mktemp -d); mkdir "$w/s"; cp "$1" "$w/s/main.atto"
c=$(cat "$GITHUB_WORKSPACE/cmd"); native=0
case "$c" in *'{out}'*) native=1;; esac
c="${c//\{src\}/$w/s/main.atto}"; c="${c//\{out\}/$w/out}"
if [ $native = 0 ]; then exec bash -c "$c"; fi
timeout 50 bash -c "$c" > "$w/log" 2>&1 || { cat "$w/log" >&2; exit 1; }
r=0; v=$("$w/out") || r=$?; echo "$v"; l=$(echo "$v" | tail -1)
if [ $r = 0 ] && [[ "$l" =~ ^[0-9]+$ ]]; then exit "$l"; fi
exit $r
