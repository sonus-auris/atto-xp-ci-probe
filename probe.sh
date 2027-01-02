# probe.sh COMPILER FIXTURES RUN.MJS
probe() { f=$1; n=${f#$FX/}; rm -f /tmp/p.$2.wasm
  out=$(timeout 20 $CC "$f" -o /tmp/p.$2.wasm 2>&1); rc=$?
  case $f in
  */reject/*) if [ $rc = 0 ]; then echo "WRONG-ACCEPT $n"; elif grep -q panicked <<<"$out"; then echo "PANIC $n $(grep -m1 -A1 panicked <<<"$out"|tr '\n' ' ')"; else echo "reject-ok $n"; fi; return;;
  esac
  if [ $rc != 0 ]; then if grep -q panicked <<<"$out"; then echo "PANIC $n $(grep -A1 -m1 panicked <<<"$out"|tr '\n' ' ')"; elif grep -q E_NOMINAL_WASM_UNSUPPORTED <<<"$out"; then echo "refused $n ${out#*UNSUPPORTED: }"; else echo "ERROR $n $(head -c 300 <<<"$out")"; fi; return; fi
  r=$(timeout 20 node $RUN /tmp/p.$2.wasm 2>&1); c=$?; l=$(tail -1 <<<"$r")
  if [ $c = 0 ]; then echo "ran $n -> $l"; else echo "RUNFAIL $n rc=$c $(grep -m1 -E 'Error' <<<"$r" | head -c 200)"; fi; }
export -f probe; export CC=$1 FX=$2 RUN=$3
# An ordinary main, so that only programs that really wait are refused.
find $FX -name "*.atto" -exec perl -pi -e "s#\bsusp fnc main\b#fnc main#" {} +
find $FX -name '*.atto' \( -path '*/pass/*' -o -path '*/reject/*' \) | sort | xargs -P 4 -I{} bash -c 'probe "$1" $$' _ {} > $4
echo "== counts"; cut -d' ' -f1 $4 | sort | uniq -c
echo "== ran, not 42"; grep '^ran' $4 | grep -v -- '-> 42$'
echo "== problems"; grep -E '^(WRONG-ACCEPT|PANIC|ERROR|RUNFAIL)' $4 | sort | cut -c1-420
echo "== refusals"; grep '^refused' $4 | sed -E 's/^refused [^ ]+ //' | sort | uniq -c | sort -rn | head -60
echo "== new dirs"; grep -E 'lambda-variables|susp-function|if-forms|unwrap-v1|function-values' $4 | grep -v reject-ok | sort | cut -c1-250
