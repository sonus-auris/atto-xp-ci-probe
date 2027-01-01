#!/usr/bin/env bash
# net-mut.sh NAME : puts one bug into the compiler
set -euo pipefail
E=compiler/Ores.Net.Compiler.Core/EventSourcedActorEmitter.cs R=compiler/Ores.Net.Compiler.Core/EventSourcedActorReader.cs
case $1 in
  add-overflow) perl -pi -e 's/if \(\(\(a \^ sum\) & \(b \^ sum\)\) < 0\) \*failed = 1;/_ = failed;/' $E ;;
  sub-overflow) perl -pi -e 's/\(\(a \^ b\) & \(a \^ difference\)\)/((a ^ b) & (b ^ difference))/' $E ;;
  mul-limit) perl -pi -e 's/0x8000000000000000UL : 0x7fffffffffffffffUL/0x8000000000000000UL : 0x8000000000000000UL/' $E ;;
  text-length) perl -pi -e 's/if \(a\.Number != b\.Number\) return false;/if (a.Number > b.Number) return false;/' $E ;;
  unknown-case) perl -pi -e 's/return failed != 0 \? failed : 2;/return failed;/' $E ;;
  refuse-after-overflow) perl -pi -e 's/return failed != 0 \? failed : 3;/return 3;/' $E ;;
  less) perl -pi -e 's/Op\.Lt => "<"/Op.Lt => "<="/' $E ;;
  field-order) perl -pi -e 's/field => \$"\{field\.Name\}:\{EventSourcedType\.Word\(field\.Kind\)\}"/field => field.Name/' $R ;;
  split-operator) perl -pi -e 's/ && Peek\(1\)\.Start == Here\.Start \+ 1//' $R ;;
esac
git diff --stat; ! git diff --quiet
