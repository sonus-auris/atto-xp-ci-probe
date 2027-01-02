# each.sh NAME COMMAND: runs the suite; {src} and {out} are replaced
n=$1; shift; printf '%s' "$*" > "$GITHUB_WORKSPACE/cmd"
cd "$GITHUB_WORKSPACE/c"
node bin/std-async-composition-v1.mjs --backend "$n" --suite match-ownership-v1 -- bash "$GITHUB_WORKSPACE/one.sh" > ../rows.json || true
sed 's/^/CASE /' ../rows.json
