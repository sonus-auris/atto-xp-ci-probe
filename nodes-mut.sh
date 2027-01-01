#!/usr/bin/env bash
# nodes-mut.sh BUG : puts one bug into the replicated commit for several streams
set -euo pipefail
e() { perl -0pi -e "$2" "$1"; }
case $1 in
  lie-stops) e src/replica.rs 's/if matches!\(\*error, Error::CorruptHistory \{ \.\. \}\) =>/if false \&\& matches!(*error, Error::CorruptHistory { .. }) =>/';;
  part-stops) e src/replica.rs 's/Error::Part \{ error, \.\. \} => refuses\(error\),/Error::Part { .. } => false,/';;
  first-only) e src/replica.rs 's/let ids: Vec<_> = parts\.iter\(\)\.map\(\|part\| part\.stream\)\.collect\(\);/let (appends, ids) = (\&appends[..1], vec![parts[0].stream]);/; s/store_all\(tx, &ids, operation, &appends,/store_all(tx, \&ids, operation, appends,/';;
  any-tenant) e src/command.rs 's/stream\.tenant\(\) != tenant/stream.tenant() != tenant \&\& false/';;
  no-check) e src/command.rs 's/several::name\(request, &ids\)\.ok\(\)\?;/let _ = request;/';;
  low-level) e src/command.rs 's/Command::AppendAll \{ \.\. \} => 5,/Command::AppendAll { .. } => 1,/';;
  swapped) e net/src/wire.rs 's/out\.push\(if first \{ 7 \} else \{ 8 \}\)/out.push(if first { 8 } else { 7 })/';;
  lost-part) e net/src/wire.rs 's/JournalError::Part \{ part, \.\. \} => \(7, \*part as i64\)/JournalError::Part { .. } => (7, 0)/';;
  guessed-none) e net/src/client.rs 's{Outcome::Refused\(JournalError::Part \{ error, \.\. \}\)\n\s*if matches!\(\*error, JournalError::SequenceConflict \{ \.\. \}\) =>}{Outcome::Refused(JournalError::Part { .. }) =>}';;
  stale-is-no) e net/src/client.rs 's/StaleEpoch \{ \.\. \} if repeated/StaleEpoch { .. } if false \&\& repeated/';;
  forgets-repeat) e net/src/client.rs 's/if applied\.repeated\n\s*&& receipts/if false \&\& receipts/';;
  sees-nothing) e net/src/client.rs 's/self\.seen = self\.seen\.max\(index\);\n    \}/let _ = index;\n    }/';;
  *) echo "unknown bug $1"; exit 1;;
esac
git diff | grep '^[+-]' ; ! git diff --quiet
