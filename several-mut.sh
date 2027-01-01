#!/usr/bin/env bash
# several-mut.sh NAME : puts one bug into the commit over several streams
set -euo pipefail
S=src/several.rs C=src/chain.rs L=src/lib.rs
case $1 in
  commit-each) perl -0pi -e 's/receipts\.push\(insert\(tx, id\.as_ref\(\), append, request, head, next\)\?\);/receipts.push(insert(tx, id.as_ref(), append, request, head, next)?);\n            tx.execute_batch("COMMIT; BEGIN IMMEDIATE")?;/' $S ;;
  any-streams) perl -pi -e 's/^    parts\.extend\(streams\);/    let _ = streams; parts.truncate(1);/' $C ;;
  order-matters) perl -pi -e 's/^    sorted\.sort_unstable\(\);/    sorted.rotate_left(0);/' $S ;;
  no-epoch) perl -pi -e 's/owned\(tx, id\.as_ref\(\), epoch\)/find(tx, id.as_ref()).and_then(|h| { let _ = epoch; h.ok_or(Error::UnknownStream) })/' $S ;;
  no-head) perl -pi -e 's/next\.push\(advance\(head, append\)\.map_err\(in_part\(part\)\)\?\)/let _ = part; next.push(head.head + append.events.len() as i64)/' $S ;;
  lost-is-new) perl -pi -e 's/if found\.iter\(\)\.all\(Option::is_none\)/if found.iter().any(Option::is_none)/' $S ;;
  lost-is-fine) perl -0pi -e 's/return Err\(in_part\(part\)\(Error::CorruptHistory \{ sequence \}\)\);/let _ = sequence;/' $S ;;
  same-stream-twice) perl -pi -e 's/ \|\| twice \{/ || (twice \&\& false) {/' $S ;;
  limits-per-part) perl -pi -e 's/let fits = events <= .*/let fits = events + effects + bytes < usize::MAX;/' $S ;;
  wrong-part) perl -pi -e 's/^        part,\n/        part: 0 * part,\n/' $S ;;
esac
git diff | grep '^[+-] '; ! git diff --quiet
