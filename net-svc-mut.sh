#!/usr/bin/env bash
# net-svc-mut.sh NAME : puts one bug into the event-sourced service
set -euo pipefail
R=runtime/Ores.Net.Runtime/EventSourcing/EventSourcedServiceV1.cs
case $1 in
  always-unknown) perl -pi -e 's/if \(_asked && _requests/if ((_asked || _stopped) && _requests/' $R ;;
  never-unknown) perl -pi -e 's/if \(_asked && _requests/if (_asked && !_stopped && _requests/' $R ;;
  second-loop) perl -pi -e 's/if \(_requests\.Count > 1\) return done\.Task;//' $R ;;
  no-limit) perl -pi -e 's/_requests\.Count > _service\.Queue && !last/false/' $R ;;
  lost-effects) perl -pi -e 's/_effects\.Enqueue\(effect\)/_ = effect/' $R ;;
  disk-on-carriers) perl -0pi -e 's/_work\.Enqueue\(\(actor, done\)\);\n.*\n/EventSourcedNativeV1.Work(actor); done.SetResult();\n/' $R ;;
  no-answer) perl -pi -e 's/while \(_requests\.TryDequeue\(out var request\)\) request\.Answer.*/_requests.Clear();/' $R ;;
  no-release) perl -pi -e 's/Ask\(EventSourcedNativeV1\.Release, reply => reply, last: true\)/Task.FromResult(0)/' $R ;;
  old-state) perl -pi -e 's/if \(now\.Version != _now\.Version .*/if (now.Epoch != _now.Epoch) _now = new(now.Version, now.Replayed, now.Epoch, now.State.ToArray());/' $R ;;
esac
git diff --stat; ! git diff --quiet
