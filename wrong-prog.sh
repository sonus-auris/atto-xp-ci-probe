#!/usr/bin/env bash
# wrong-prog.sh BUG : a program in the test breaks the protocol
set -euo pipefail
T=net/tests/groups.rs
case $1 in
  decides-alone) perl -0pi -e 's/let decision = settle\(&mut accounts\[home\], &waits\.id\)\?;/let _ = settle; let decision = Decision::Cancelled;/' $T;;
  none-means-no) perl -0pi -e 's/(            return Ok\(decision\);\n        \}\n)/$1        if true {\n            return Ok(Decision::Cancelled);\n        }\n/' $T;;
  lost-means-no) perl -0pi -e 's/    paid\?;\n/    if let Err(error) = paid {\n        let _ = accounts[to].follow(&id, Decision::Cancelled);\n        return Err(error);\n    }\n/' $T;;
  step-none-means-no) T=tests/prepared.rs; perl -0pi -e "s|let _ = bank\.cancel\(0, \"t\"\);\n\s*Asks::Heard\(bank\.decision\(0, \"t\"\)\)|Asks::Heard(Some(Cancelled))|" $T;;
  step-pays-early) T=tests/prepared.rs; perl -0pi -e "s|&& promised\n|&& (promised \|\| true)\n|" $T;;
  step-follows-first) T=tests/prepared.rs; perl -0pi -e "s|Some\(if paid \{ Committed \} else \{ Cancelled \}\)|Some(Cancelled)|" $T;;
esac
git diff | grep '^[+-]'; ! git diff --quiet
