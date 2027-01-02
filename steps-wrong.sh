#!/usr/bin/env bash
# steps-wrong.sh BUG : the program or the next owner breaks the rules
set -euo pipefail
T=net/tests/steps.rs
case $1 in
  alone) perl -0pi -e 's/let decision = settle\(&mut home, &waits\.id\)\.unwrap\(\);/let _ = (settle, &mut home); let decision = Decision::Cancelled;/' $T;;
  lost-means-no) perl -0pi -e "$(cat "$(dirname "$0")"/lm.pl)" $T;;
  forgets) perl -0pi -e 's/let waits = receiver\.stream\.in_doubt\(\)\.unwrap\(\);/let waits = receiver.stream.in_doubt().unwrap().filter(|_| case.step != 2);/' $T;;
esac
git diff | grep '^[+-]'; ! git diff --quiet
