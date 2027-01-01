#!/bin/bash
# run.sh BACKEND SIDE: build one compiler and run every shared library guest.
set -uo pipefail
B=$1; out=$PWD/out; mkdir -p out; t=$RUNNER_TEMP
get() { git init -q $1 && git -C $1 fetch -q --depth 1 https://github.com/atto-lang/atto-source.$1.git $2 && git -C $1 checkout -q FETCH_HEAD || exit 1; }
rustup toolchain install 1.97.0 --profile minimal --no-self-update >/dev/null 2>&1; rustup target add wasm32-unknown-unknown --toolchain 1.97.0 >/dev/null 2>&1
cargo +1.97.0 build -q --release --locked --manifest-path common/tools/atto-guests/Cargo.toml --target-dir $t/guests || exit 1
runner=; jobs=4
case $B in
  java|graal)
    [ $B = java ] && sha=$JAVA || sha=$GRAAL; get $B $sha; cd $B
    (mvn -B -ntp -q compile || mvn -B -ntp -q compile) > $out/build.log 2>&1 || { tail -20 $out/build.log; exit 1; }
    mvn -B -ntp -q dependency:build-classpath -Dmdep.outputFile=$t/cp >/dev/null 2>&1 || exit 1
    c="java -XX:TieredStopAtLevel=1 -cp $PWD/target/classes:$(cat $t/cp) dev.oreslang.launcher.OresMain"; cd ..;;
  llvm-nominal)
    sha=$LLVM; get llvm $sha
    cargo +1.97.0 build -q --release --locked --manifest-path llvm/nominal-compiler/Cargo.toml --bin atto-llvm || exit 1
    c="env CC=clang ATTO_RUNTIME_OBJECTS=$t/runtime sh $PWD/llvm/scripts/compile-nominal-aot.sh $PWD/llvm/nominal-compiler/target/release/atto-llvm";;
  cranelift)
    sha=$CRANELIFT; get cranelift $sha; get llvm $LLVM
    (cd cranelift && cargo build -q --release --locked --bins) 2>&1 | grep -E '^error' ; n=cranelift/target/release/orescranelift; [ -x $n ] || n=cranelift/target/release/attoc-cranelift
    c="env ATTO_NATIVE_RUNTIME=$PWD/llvm/src/main/cpp/oreslang/runtime sh $PWD/cranelift/scripts/compile-nominal-aot.sh $PWD/$n";;
  net)
    sha=$NET; get net $sha; (cd net && dotnet build compiler/Ores.Net.Compiler -c Release -v q -o $t/compiler && dotnet build runtime/Ores.Net.Runtime.Http -c Release -v q -o $t/runtime) > $out/build.log 2>&1 || { tail -20 $out/build.log; exit 1; }
    c="sh $PWD/net/scripts/compile-shared-program.sh $t/compiler $t/runtime";;
  rs)
    sha=$RS; get rs $sha; (cd rs && cargo +1.97.0 build -q --release --locked --bin attoc) 2>&1 | grep -E '^error'; c=$PWD/rs/target/release/attoc; runner='node tools/atto-guests/wasm-main.mjs';;
  rs-nominal)
    sha=$RS; get rs $sha; (cd rs && cargo +1.97.0 build -q --release --locked --manifest-path nominal/wasm/Cargo.toml --target-dir $t/nom) 2>&1 | grep -E '^error'; c=$t/nom/release/atto-nominal-wasm; runner='node tools/atto-guests/wasm-main.mjs';;
esac
cd common
$t/guests/release/atto-guests run --backend $B --compiler "$c" ${runner:+--runner "$runner"} --revision $sha --jobs $jobs --timeout 180 --out $out/$B.tsv > $out/run.log 2>&1; echo "run $?"; tail -3 $out/run.log
grep -v '^#' $out/$B.tsv | cut -f2 | sort | uniq -c
