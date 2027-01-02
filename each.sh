# each.sh NAME COMMAND...: {src} and {out} are replaced; prints one line per program
n=$1; shift
for f in "$GITHUB_WORKSPACE"/p/*.atto; do b=$(basename "$f" .atto); w=$(mktemp -d); mkdir "$w/s"; cp "$f" "$w/s/main.atto"; c="${*//\{src\}/$w/s/main.atto}"; c="${c//\{out\}/$w/out}"
  if timeout 120 bash -c "$c" > "$w/log" 2>&1; then if [ -e "$w/out" ]; then r=0; v=$(timeout 30 "$w/out" 2>&1) || r=$?; echo "ROW $n $b accepted exit=$r out=$(echo "$v" | tail -1 | cut -c1-80)"; else echo "ROW $n $b accepted $(tail -1 "$w/log" | cut -c1-80)"; fi
  else echo "ROW $n $b refused $(grep -m1 -E 'E_|error|Error|oresnet|NET_' "$w/log" | tr -d '\r' | cut -c1-170)"; fi; done
