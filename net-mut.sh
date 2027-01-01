#!/usr/bin/env bash
# net-mut.sh NAME : puts one bug into the C# types
set -euo pipefail
E=compiler/Ores.Net.Compiler.Core/EventSourcedActorTypes.cs R=runtime/Ores.Net.Runtime/EventSourcing/EventSourcedTypedV1.cs
case $1 in
  byte-order) perl -pi -e 's/Int64BigEndian/Int64LittleEndian/' $R ;;
  any-bool) perl -pi -e 's/1 => true, _ => throw Corrupt\(\)/_ => true/' $R ;;
  extra-bytes) perl -pi -e 's/if \(!_rest\.IsEmpty\) throw Corrupt\(\);//' $R ;;
  reads-any-prefix) perl -pi -e 's/stored\.StartsWith\("enum\\n", StringComparison\.Ordinal\) && //' $R ;;
  reads-only-same) perl -pi -e 's/stored == Text \|\| .*/stored == Text;/' $R ;;
  case-number) perl -pi -e 's/\{i \+ 1\}/{i}/g' $E ;;
  field-swap) perl -pi -e 's/"\{fields\[i\]\} = from/"{fields[fields.Length - 1 - i]} = from/; s/\$"\{fields\[i\]\} = from/\$"{fields[fields.Length - 1 - i]} = from/' $E ;;
  name-clash) perl -pi -e 's/ \|\| others\.Contains\(name\)//' $E ;;
esac
git diff --stat; ! git diff --quiet
