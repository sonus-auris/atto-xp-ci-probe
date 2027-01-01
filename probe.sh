#!/bin/bash
# probe.sh BACKEND COMPILER... : run old and new versions of the changed programs.
b=$1; shift; mkdir -p out
cd conf; files=$(git diff --name-only --diff-filter=M HEAD~3 HEAD -- '*.atto'); cd ..
for v in old new; do for f in $files; do
  d=$(mktemp -d); s=$d/src/$(basename $f); mkdir -p $d/src; if [ $v = old ]; then git -C conf show HEAD~3:$f > $s; else git -C conf show HEAD:$f > $s; fi
  case $b in
    llvm) m=$("$@" --emit-nominal-llvm-v1 $s -o $d/a 2>&1);;
    cranelift) m=$("$@" emit-hosted-nominal-object-v1 $s 2>&1 >$d/a);;
    rs) m=$("$@" --check $s 2>&1); c=$?; [ $c = 0 ] && echo ok > $d/a;;
    net) m=$("$@" emit-owned-nominal-modules-csharp $s --root $d/src --out $d/a.cs 2>&1); [ -s $d/a.cs ] && mv $d/a.cs $d/a;;
  esac
  [ -s $d/a ] && r=ACCEPTED || r="REFUSED $(echo "$m" | tail -1 | sed "s#$d/src/##g" | cut -c1-260)"
  printf '%s\t%s\t%s\n' "$f" $v "$r" >> out/$b.tsv
done; done
sort out/$b.tsv
