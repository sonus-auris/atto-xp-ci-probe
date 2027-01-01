#!/usr/bin/env bash
# prep-mut.sh BUG : puts one bug into prepare and decide
set -euo pipefail
P=src/prepared.rs
e() { perl -0pi -e "$2" "$1"; }
case $1 in
  not-reserved) e $P 's/true => Err\(Error::Reserved\),/true => Ok(()),/';;
  no-trigger) e $P 's/WHEN NEW\.head<>OLD\.head AND/WHEN 0 AND/';;
  late-prepare) e $P 's/if let Some\(\(decision, receipt\)\) = decided\(tx, id, append\.operation, request\)\? \{/if let Some((decision, receipt)) = decided(tx, id, append.operation, request)?.filter(|_| false) {/';;
  cancel-is-commit) e $P 's/let request = chain::cancelled\(request\);/let request = *request;/';;
  commit-after-cancel) e $P 's/Some\(\(Decision::Cancelled, _\)\) => return Err\(Error::OperationConflict\)/Some((Decision::Cancelled, receipt)) => return Ok(receipt)/';;
  cancel-after-commit) e $P 's/Some\(\(Decision::Committed, _\)\) => return Err\(Error::OperationConflict\)/Some((Decision::Committed, receipt)) => return Ok(receipt)/';;
  damage-unseen) e $P 's/if chain::promise\(id, operation, request, \*expected, home, change\) != stored/if chain::promise(id, operation, request, *expected, home, change) != stored \&\& false/';;
  old-owner) e $P 's/let current = owned\(tx, id, epoch\)\?;/let _ = epoch; let current = find(tx, id)?.ok_or(Error::UnknownStream)?;/g';;
  other-request) e $P 's/if one\.request != \*request \{/if false {/g; s/Some\(one\) if one\.request != \*request =>/Some(one) if false \&\& one.request != *request =>/';;
  still-waits) e $P 's/(        if one\.request != \*request \{\n            return Err\(Error::OperationConflict\);\n        \}\n)        tx\.execute\("DELETE FROM prepared WHERE stream=\?1", \[id\]\)\?;/$1/';;
  effects-lost) e $P 's/outbox: &outbox,/outbox: \&outbox[..0],/';;
  no-head-check) e $P 's/    advance\(&current, append\)\?;/    let _ = advance(\&current, append);/';;
  stops-node) e src/replica.rs 's/        \| Error::Reserved\n        \| Error::NotPrepared\n//';;
  cancel-needs-promise) e $P 's/    let append = Append \{\n        epoch,\n        expected: current\.head,/    if promised(tx, id)?.is_none() { return Err(Error::NotPrepared); }\n    let append = Append {\n        epoch,\n        expected: current.head,/';;
  *) echo "unknown bug $1"; exit 1;;
esac
git diff | grep '^[+-]' ; ! git diff --quiet
