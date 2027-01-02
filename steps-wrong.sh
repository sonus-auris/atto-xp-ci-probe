#!/usr/bin/env bash
# steps-wrong.sh BUG : the program or the next owner breaks the rules
set -euo pipefail
T=net/tests/steps.rs
case $1 in
  alone) perl -0pi -e 's/let decision = settle\(&mut home, &waits\.id\)\.unwrap\(\);/let _ = (settle, &mut home); let decision = Decision::Cancelled;/' $T;;
  lost-means-no) perl -0pi -e 's/(    if case\.stays \{\n)/$1        if case.step == 1 \&\& case.moment != Moment::Before {\n            let id = id(&transfer.operation);\n            transfer.accounts[1].follow(&id, Decision::Cancelled).unwrap();\n            return [START; 2];\n        }\n/' $T;;
  forgets) perl -0pi -e 's/let waits = receiver\.stream\.in_doubt\(\)\.unwrap\(\);/let waits = receiver.stream.in_doubt().unwrap().filter(|_| case.step != 2);/' $T;;
esac
git diff | grep '^[+-]'; ! git diff --quiet
