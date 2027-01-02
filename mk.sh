#!/bin/bash
# mk.sh REPO BASE_SHA MY_SHA : writes the full Java suite gate
cat > .github/workflows/gate.yml <<Y
# Runs all Java tests of an exact public atto-lang commit and of its base, in parts.
name: full java suite
on: { push: { branches: ['core-fnval-java-*'] } }
permissions: { contents: read }
defaults: { run: { shell: bash } }
jobs:
  suite:
    strategy: { fail-fast: false, matrix: { sha: [$2, $3], part: [0, 1, 2, 3] } }
    runs-on: ubuntu-24.04
    timeout-minutes: 75
    steps:
      - name: Fetch
        run: |
          set -euo pipefail
          git init -q src; git -C src fetch -q --depth=1 https://github.com/atto-lang/$1.git \${{ matrix.sha }}; git -C src checkout -q FETCH_HEAD; git -C src rev-parse HEAD
      - uses: actions/setup-java@cf277c60eb25467037889841efdb72551f06f6c3
        with: { distribution: graalvm, java-version: '25' }
      - name: Build
        run: cd src; for n in 1 2 3; do mvn -B -ntp -q test-compile && break; [ \$n = 3 ] && exit 1; sleep 15; done
      - name: Test
        run: |
          cd src; (cd target/test-classes; find . -name '*Test.class' | sed 's#^\./##; s#\.class\$#.java#' | LC_ALL=C sort) | awk 'NR % 4 == \${{ matrix.part }}' > ../list; wc -l ../list
          timeout 3900 mvn -B -ntp surefire:test -Dsurefire.includesFile=\$PWD/../list -DforkCount=3 -DreuseForks=true -Dmaven.test.failure.ignore=true -DfailIfNoTests=false > ../log.txt 2>&1 || echo "mvn exit \$?"
          tail -5 ../log.txt | cut -c1-300
          cat > ../r.mjs <<'Z'
          import fs from "node:fs"; let n = 0, s = 0; const d = "target/surefire-reports/", bad = [];
          for (const f of fs.readdirSync(d).filter((x) => x.endsWith(".xml"))) {
            const x = fs.readFileSync(d + f, "utf8");
            for (const m of x.matchAll(/<testcase name="([^"]*)" classname="([^"]*)"[^>]*?(\/>|>([\s\S]*?)<\/testcase>)/g)) { n++; if (/<skipped/.test(m[4] ?? "")) s++; else if (/<(failure|error)/.test(m[4] ?? "")) bad.push(m[2] + "#" + m[1]); }
          }
          for (const b of bad.sort()) console.log("FAILED " + b); console.log("RAN " + n + " skipped " + s + " failed " + bad.length + " classes " + fs.readdirSync(d).filter((x) => x.endsWith(".xml")).length);
          Z
          node ../r.mjs
Y
