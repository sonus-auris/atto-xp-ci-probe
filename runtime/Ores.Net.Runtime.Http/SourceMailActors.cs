using System.Runtime.CompilerServices;
using System.Buffers.Binary;
using System.Text;

namespace Ores.Net.Runtime.Http;

public sealed record SourceSendAck(long Sequence);
public sealed record SourceSendError(long Code, string Message);

/// <summary>State is null for a stateless actor.</summary>
public sealed record SourceMailActorBehavior(Func<SourceMail, Task> RunReceive, SourceActorState? State,
    Func<SourceLocalActorContext, Task>? TearDown = null);

public readonly struct SourceStepAwait(Task task)
{
    public Awaiter GetAwaiter() => new(task);

    public readonly struct Awaiter(Task task) : ICriticalNotifyCompletion
    {
        public bool IsCompleted => task.IsCompleted;
        public void GetResult()
        {
            SourceMailActorRef.CommitStep(task);
            GuestAwaitResults.ObserveCompleted(task);
        }
        public void OnCompleted(Action continuation) => task.GetAwaiter().OnCompleted(continuation);
        public void UnsafeOnCompleted(Action continuation) => task.GetAwaiter().UnsafeOnCompleted(continuation);
    }
}

public readonly struct SourceStepAwait<T>(Task<T> task)
{
    public Awaiter GetAwaiter() => new(task);

    public readonly struct Awaiter(Task<T> task) : ICriticalNotifyCompletion
    {
        public bool IsCompleted => task.IsCompleted;
        public T GetResult()
        {
            SourceMailActorRef.CommitStep(task);
            return GuestAwaitResults.ReadCompleted(task);
        }
        public void OnCompleted(Action continuation) => task.GetAwaiter().OnCompleted(continuation);
        public void UnsafeOnCompleted(Action continuation) => task.GetAwaiter().UnsafeOnCompleted(continuation);
    }
}

public sealed class SourceActorFailureException(string message, Exception inner) : Exception(message, inner);

/// <summary>One admitted message. Its receive may suspend: every resumed
/// segment runs as a separate physical turn of the owning actor.</summary>
public sealed class SourceMail : SourceLocalActorContext
{
    private object? _payload;
    public long Sequence { get; }
    internal SourceMail(ActorContext actor, long sequence, object payload) : base(actor)
    { Sequence = sequence; _payload = payload; }

    public bool Is<T>() => _payload is T;
    public T Value<T>() => _payload is T value ? value :
        throw new InvalidOperationException("Actor mail has a different message type or was already taken");
    public T TakeValue<T>()
    {
        T value = Value<T>();
        _payload = null;
        return value;
    }
}

/// <summary>Counts accepted messages until their receive finishes. Work a
/// receive sends is counted before that receive ends, so zero is quiescence.</summary>
internal sealed class SourceMailQuiescence
{
    private readonly object _gate = new();
    private long _pending;
    private TaskCompletionSource? _idle;
    internal void Add() { lock (_gate) ++_pending; }
    internal void Release(long count = 1)
    {
        TaskCompletionSource? idle = null;
        lock (_gate)
        {
            _pending -= count;
            if (_pending == 0) { idle = _idle; _idle = null; }
        }
        idle?.TrySetResult();
    }
    internal Task WhenIdle()
    {
        lock (_gate)
            return _pending == 0 ? Task.CompletedTask
                : (_idle ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
    }
}

/// <summary>A general actor that receives ActorMail&lt;T&gt;. An ordinary actor
/// admits further receives while others are suspended; a serial actor admits
/// one at a time. Guest code only ever runs on this actor's physical turns.</summary>
public sealed class SourceMailActorRef
{
    internal const int DataCapacity = 512, MaximumLiveReceives = 64, MaximumRestarts = 3;
    private const int InlineTextBytes = 256 * 1024;
    private static readonly long RestartWindow = 10 * System.Diagnostics.Stopwatch.Frequency;
    private enum Token : byte { Start, Int, Bool, Text, Object, Resume, Pump, Stop }

    private readonly object _gate = new();
    private readonly ActorRuntime _runtime;
    private readonly string _name;
    // Null while the actor is only reserved: its mail waits.
    private Func<SourceLocalActorContext, Task<SourceMailActorBehavior>>? _factory;
    private readonly SourceMailQuiescence _quiescence;
    private readonly Action<string> _report;
    private readonly Func<Func<Task>, Task> _enter;
    private readonly int _capacity, _maximumLive;
    private readonly CancellationTokenSource _ending = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Dictionary<long, object> _objects = [];
    private readonly Dictionary<long, (Frame Scheduler, Task Task)> _resumes = [];
    // Turn-confined: messages held back while the live-receive limit is reached.
    private readonly Queue<(long Sequence, object Payload)> _deferred = [];
    private readonly HashSet<Frame> _live = [];
    // Resumptions held back while another frame must not be interleaved.
    private readonly Queue<(Frame Scheduler, Task Task)> _heldResumes = [];
    // The start or tear_down hook runs alone. A frame waiting for its own
    // implicit output keeps the turn: source order shows no suspension there.
    private Frame? _exclusive, _holder;
    private object[]? _stored;
    private bool _pumpPosted, _stopRequested, _restarted;
    private readonly Queue<long> _failures = [];
    // Turn-confined: sends of the running turn. Each target already counts
    // them, so room is reserved; they are published when the turn commits.
    private readonly List<(SourceMailActorRef Target, long Sequence, byte[] Bytes)> _outbox = [];
    private ActorRef _actor;
    private SourceMailActorBehavior? _behavior;
    private Exception? _failure;
    private long _nextSequence, _nextResume;
    private int _queued, _outstanding;
    private bool _stopping, _stopPosted, _ended, _dropped;

    private SourceMailActorRef(ActorRuntime runtime, string name, int maximumLive, int capacity,
        SourceMailQuiescence quiescence, Action<string> report, Func<Func<Task>, Task> enter,
        Func<SourceLocalActorContext, Task<SourceMailActorBehavior>>? factory)
    {
        _runtime = runtime; _name = name; _maximumLive = maximumLive; _capacity = capacity;
        _quiescence = quiescence; _report = report; _enter = enter; _factory = factory;
    }

    internal long Id { get; private init; }
    internal ActorRuntime.ActorWorkersSupervisor? Workers { get; private init; }
    // The actor whose guest code is running on this carrier, if any.
    internal static SourceMailActorRef? Current => (TaskScheduler.Current as Frame)?.Owner;

    // Stands in for an actor whose record was already released.
    internal static SourceMailActorRef Released()
    {
        var actor = new SourceMailActorRef(null!, "released", 1, 1, new(), _ => { }, null!, null!) { _ended = true, _stopping = true };
        actor._ready.TrySetException(new InvalidOperationException("Actor has ended"));
        _ = actor._ready.Task.Exception;
        actor._done.TrySetResult();
        return actor;
    }

    internal static SourceMailActorRef Spawn(long id, ActorRuntime runtime, HostContinuationScheduler scheduler, ActorKind kind,
        string name, bool serial, SourceMailQuiescence quiescence, Action<string> report, Func<Func<Task>, Task> enter,
        Func<SourceLocalActorContext, Task<SourceMailActorBehavior>>? factory,
        ActorRuntime.ActorWorkersSupervisor? workers = null, int mailboxCapacity = 0, bool nested = false)
    {
        var actor = new SourceMailActorRef(runtime, name, serial ? 1 : MaximumLiveReceives,
            mailboxCapacity == 0 ? DataCapacity : Math.Min(DataCapacity, mailboxCapacity), quiescence, report, enter, factory) { Id = id, Workers = workers };
        // The DATA bound is enforced here. The runtime mailbox stays wider so
        // full DATA can never refuse a resumption or a stop.
        actor._actor = nested ? runtime.SpawnFromTurn(workers, kind, actor.Dispatch)
            : workers is not null ? runtime.SpawnUnderWorkers(workers, kind, actor.Dispatch)
            : runtime.Spawn(kind, actor.Dispatch);
        Task retirement = runtime.ObserveTermination(actor._actor);
        _ = scheduler.Run(() => actor.ObserveRetirementAsync(retirement));
        if (factory is not null) runtime.PostHostMessage(actor._actor, [(byte)Token.Start]);
        return actor;
    }

    internal void StartReserved(Func<SourceLocalActorContext, Task<SourceMailActorBehavior>> factory)
    {
        lock (_gate)
        {
            if (_factory is not null || _dropped) throw new InvalidOperationException("Actor slot was already spawned or dropped");
            _factory = factory;
            if (_ended) return;
            _runtime.PostHostMessage(_actor, [(byte)Token.Start]);
        }
    }

    /// <summary>Ends an actor that was reserved and never spawned. Mail that
    /// waited for it is discarded.</summary>
    internal void DropReserved()
    {
        lock (_gate)
        {
            if (_factory is not null || _dropped) return;
            _dropped = _stopping = true;
            if (!_ended) PostStopLocked();
        }
    }

    public Task GetReady() => _ready.Task;
    public Task GetDone() => _done.Task;

    public SourceOperation<SourceSendAck, SourceSendError> Send<T>(T message) where T : notnull => Admit(message);

    /// <summary>Tries to put one message into this actor's mailbox.</summary>
    internal SourceOperation<SourceSendAck, SourceSendError> Admit(object message)
    {
        lock (_gate)
        {
            if (_ended || _dropped) return Refuse(3, "TERMINATED: actor " + _name + " has ended");
            if (_stopping) return Refuse(2, "CLOSED: actor " + _name + " is stopping");
            if (_queued >= _capacity) return Refuse(1, "FULL: mailbox of actor " + _name + " is full");
            long sequence = _nextSequence;
            Token token = message switch { long => Token.Int, bool => Token.Bool, string => Token.Text, _ => Token.Object };
            int size = message is string text ? Encoding.UTF8.GetByteCount(text) : 8;
            if (size > InlineTextBytes) { token = Token.Object; size = 8; }
            byte[] bytes = new byte[9 + (token == Token.Object ? 0 : size)];
            bytes[0] = (byte)token;
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(1), sequence);
            if (token == Token.Int) BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(9), (long)(object)message);
            else if (token == Token.Bool) bytes[9] = (bool)(object)message ? (byte)1 : (byte)0;
            else if (token == Token.Text) Encoding.UTF8.GetBytes((string)(object)message, bytes.AsSpan(9));
            else _objects.Add(sequence, message);
            // Count before publication: the actor may finish at once.
            _quiescence.Add();
            if (Current is { } sender) sender._outbox.Add((this, sequence, bytes));
            else if (ActorRuntime.CurrentTurn is { } turn)
                turn.StageHostSend(() => PublishReserved(sequence, bytes), () => DiscardReserved(sequence));
            else
            {
                try { _runtime.PostHostMessage(_actor, bytes); }
                catch (InvalidOperationException)
                {
                    _objects.Remove(sequence);
                    _quiescence.Release();
                    return Refuse(1, "FULL: mailbox of actor " + _name + " cannot admit the message");
                }
            }
            ++_nextSequence; ++_queued; ++_outstanding;
            return SourceOperation<SourceSendAck, SourceSendError>.Success(new SourceSendAck(sequence));
        }
    }

    private static SourceOperation<SourceSendAck, SourceSendError> Refuse(long code, string message) =>
        SourceOperation<SourceSendAck, SourceSendError>.Failure(new SourceSendError(code, message));

    private void PublishReserved(long sequence, byte[] bytes)
    {
        lock (_gate)
        {
            if (_ended) return;
            try { _runtime.PostHostMessage(_actor, bytes); }
            catch (InvalidOperationException) when ((Token)bytes[0] == Token.Text)
            {
                // Text beyond the mailbox's byte budget waits beside it.
                _objects.Add(sequence, Encoding.UTF8.GetString(bytes.AsSpan(9)));
                byte[] token = bytes[..9];
                token[0] = (byte)Token.Object;
                _runtime.PostHostMessage(_actor, token);
            }
        }
    }

    private void DiscardReserved(long sequence)
    {
        lock (_gate)
        {
            if (_ended) return;
            _objects.Remove(sequence);
            --_queued;
            if (--_outstanding == 0 && _stopping) PostStopLocked();
        }
        _quiescence.Release();
    }

    // State and outbound mail commit together, or neither does.
    private void CommitTurn()
    {
        _behavior?.State?.Commit();
        foreach (var (target, sequence, bytes) in _outbox) target.PublishReserved(sequence, bytes);
        _outbox.Clear();
    }

    private void DiscardOutbox()
    {
        foreach (var (target, sequence, _) in _outbox) target.DiscardReserved(sequence);
        _outbox.Clear();
    }

    /// <summary>Graceful: closes admission, lets accepted messages finish, then
    /// runs tear_down on the actor's own turn.</summary>
    public void Stop()
    {
        lock (_gate)
        {
            if (_stopping || _ended) return;
            _stopping = true;
            if (_outstanding == 0) PostStopLocked();
        }
    }

    private void PostStopLocked()
    {
        if (_stopPosted) return;
        _stopPosted = true;
        try { _runtime.PostHostMessage(_actor, [(byte)Token.Stop]); }
        catch (InvalidOperationException) { try { _runtime.Stop(_actor); } catch (InvalidOperationException) { } }
    }

    private void Dispatch(ActorContext context, ReadOnlyMemory<byte> memory)
    {
        ReadOnlySpan<byte> bytes = memory.Span;
        var token = (Token)bytes[0];
        switch (token)
        {
            case Token.Start: Start(context); return;
            case Token.Pump: Pump(context); return;
            case Token.Stop:
                _stopRequested = true;
                if (_exclusive is null) BeginTearDown(context);
                return;
            case Token.Resume:
            {
                (Frame Scheduler, Task Task) resume;
                lock (_gate)
                    if (!_resumes.Remove(BinaryPrimitives.ReadInt64LittleEndian(bytes[1..]), out resume)) return;
                if (_holder is not null && _holder != resume.Scheduler) _heldResumes.Enqueue(resume);
                else Run(context, resume.Scheduler, resume.Task);
                return;
            }
        }
        long sequence = BinaryPrimitives.ReadInt64LittleEndian(bytes[1..]);
        object? payload;
        lock (_gate)
        {
            if (_ended) return;
            payload = token switch
            {
                Token.Int => BinaryPrimitives.ReadInt64LittleEndian(bytes[9..]),
                Token.Bool => bytes[9] != 0,
                Token.Text => Encoding.UTF8.GetString(bytes[9..]),
                _ => _objects.Remove(sequence, out object? moved) ? moved : null
            };
        }
        if (payload is null) throw new InvalidOperationException("Actor mail lost its payload");
        if (!CanBegin || _deferred.Count != 0 || _heldResumes.Count != 0) _deferred.Enqueue((sequence, payload));
        else Begin(context, sequence, payload);
    }

    private bool CanBegin => _exclusive is null && _holder is null && _behavior is not null && _live.Count < _maximumLive;

    private void Start(ActorContext context)
    {
        var start = new SourceLocalActorContext(context) { Stored = _stored, Restarted = _restarted };
        _stored = null;
        BeginExclusive(context, start, async () => _behavior = await _factory!(start), Started);
    }

    private void Started(ActorContext context)
    {
        if (_behavior!.State is { } state)
        {
            state.TurnScoped = true;
            state.Commit();
        }
        context.StageHostReply(() => _ready.TrySetResult(),
            () => _ready.TrySetException(new InvalidOperationException("Actor " + _name + " start was discarded")));
        if (_stopRequested) BeginTearDown(context);
    }

    private void BeginTearDown(ActorContext context)
    {
        if (_ended) return;
        if (_behavior?.TearDown is not { } hook) { End(context); return; }
        var teardown = new SourceLocalActorContext(context);
        BeginExclusive(context, teardown, () => hook(teardown), End);
    }

    private void BeginExclusive(ActorContext context, SourceLocalActorContext frameContext, Func<Task> body,
        Action<ActorContext> completed)
    {
        var frame = new Frame(this, frameContext, completed);
        _exclusive = frame;
        Begin(context, frame, body);
    }

    private void Begin(ActorContext context, long sequence, object payload)
    {
        lock (_gate) --_queued;
        var mail = new SourceMail(context, sequence, payload);
        var frame = new Frame(this, mail, null);
        _live.Add(frame);
        SourceMailActorBehavior behavior = _behavior!;
        Begin(context, frame, () => behavior.RunReceive(mail));
    }

    private void Begin(ActorContext context, Frame frame, Func<Task> body)
    {
        CancellationToken prior = SourceHttpEnvironment.TaskCancellation.Value;
        SourceHttpEnvironment.TaskCancellation.Value = _ending.Token;
        try { frame.Entry = new Task(() => frame.Body = _enter(body), CancellationToken.None, TaskCreationOptions.DenyChildAttach); }
        finally { SourceHttpEnvironment.TaskCancellation.Value = prior; }
        Run(context, frame, frame.Entry);
    }

    private void Run(ActorContext context, Frame frame, Task segment)
    {
        if (_ended || frame.Retired) return;
        if (_holder == frame) _holder = null;
        frame.RunTurn(context, segment);
        Task outcome = frame.Body ?? frame.Entry;
        if (outcome.IsFaulted || outcome.IsCanceled)
        {
            Exception failure = outcome.Exception?.InnerException ?? new OperationCanceledException("actor turn was cancelled");
            if (frame.Completed is null) Fail(context, failure);
            else FailHook(context, frame, failure);
            return;
        }
        if (outcome.IsCompleted)
        {
            frame.Retired = true;
            if (_holder == frame) _holder = null;
            CommitTurn();
            if (frame.Completed is { } completed)
            {
                _exclusive = null;
                completed(context);
            }
            else
            {
                _live.Remove(frame);
                Settle(1);
            }
        }
        // An explicit suspension is a commit point; held output is not.
        else if (_holder != frame) CommitTurn();
        SchedulePump();
    }

    private void FailHook(ActorContext context, Frame frame, Exception failure)
    {
        // A failed start settles READY and DONE; it is never restarted.
        DiscardOutbox();
        _failure = failure;
        frame.Retired = true;
        _ready.TrySetException(new SourceActorFailureException("actor " + _name + " failed to start: " + failure.Message, failure));
        _ = _ready.Task.Exception;
        End(context);
    }

    private void SchedulePump()
    {
        if (_ended || _pumpPosted || _holder is not null ||
            _heldResumes.Count == 0 && (_deferred.Count == 0 || !CanBegin)) return;
        _pumpPosted = true;
        try { _runtime.PostHostMessage(_actor, [(byte)Token.Pump]); }
        catch (InvalidOperationException) { _pumpPosted = false; }
    }

    private void Pump(ActorContext context)
    {
        _pumpPosted = false;
        if (_ended || _holder is not null) return;
        if (_heldResumes.TryDequeue(out var held)) Run(context, held.Scheduler, held.Task);
        else if (CanBegin && _deferred.TryDequeue(out var next)) Begin(context, next.Sequence, next.Payload);
        SchedulePump();
    }

    private void Settle(int receives)
    {
        lock (_gate)
        {
            _outstanding -= receives;
            if (_stopping && _outstanding == 0) PostStopLocked();
        }
        _quiescence.Release(receives);
    }

    // The failed message and every suspended receive of this incarnation are
    // abandoned. Messages that never started stay queued for the next one.
    private void Fail(ActorContext context, Exception failure)
    {
        DiscardOutbox();
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        while (_failures.TryPeek(out long oldest) && now - oldest > RestartWindow) _failures.Dequeue();
        _failures.Enqueue(now);
        int abandoned = _live.Count;
        foreach (Frame frame in _live) frame.Retired = true;
        lock (_gate)
            foreach (long resume in _resumes.Keys.ToArray())
                if (_resumes[resume].Scheduler.Retired) _resumes.Remove(resume);
        _live.Clear();
        _heldResumes.Clear();
        _holder = null;
        if (_failures.Count > MaximumRestarts)
        {
            _failure = failure;
            _report("actor " + _name + " ended after a failure: " + failure.Message);
            End(context);
            return;
        }
        _report("actor " + _name + " restarted after a failure: " + failure.Message);
        SourceActorState? state = _behavior!.State;
        _stored = state?.ExportCommitted(context);
        state?.Release(context);
        _behavior = null;
        _restarted = true;
        Settle(abandoned);
        Start(context);
    }

    private void End(ActorContext context)
    {
        DiscardOutbox();
        int abandoned;
        lock (_gate)
        {
            if (_ended) return;
            _ended = _stopping = true;
            abandoned = _outstanding;
            _outstanding = _queued = 0;
            _objects.Clear();
            _resumes.Clear();
        }
        _deferred.Clear();
        _heldResumes.Clear();
        foreach (Frame frame in _live) frame.Retired = true;
        _live.Clear();
        _ending.Cancel();
        _quiescence.Release(abandoned);
        _runtime.Stop(context.Self);
    }

    private async Task ObserveRetirementAsync(Task retirement)
    {
        Exception? fault = null;
        try { await retirement; }
        catch (Exception error) { fault = error; }
        int abandoned;
        lock (_gate)
        {
            abandoned = _outstanding;
            _outstanding = _queued = 0;
            _ended = _stopping = true;
        }
        if (abandoned != 0) _quiescence.Release(abandoned);
        DiscardOutbox();
        fault ??= _failure;
        _ready.TrySetException(fault ?? new InvalidOperationException("Actor " + _name + " ended before it was ready"));
        _ = _ready.Task.Exception;
        if (fault is null) _done.TrySetResult();
        else
        {
            _done.TrySetException(new SourceActorFailureException("actor " + _name + " failed: " + fault.Message, fault));
            _ = _done.Task.Exception;
        }
        _behavior = null;
    }

    // Called where generated code waits for output the source did not await.
    internal static void HoldCurrentTurn()
    {
        if (TaskScheduler.Current is Frame frame) frame.Hold();
    }

    /// <summary>An await a source program wrote. The step it ends commits
    /// even when the work had already finished and the receive never paused.</summary>
    public static SourceStepAwait AwaitStep(Task task) => new(task);
    /// <inheritdoc cref="AwaitStep(Task)"/>
    public static SourceStepAwait<T> AwaitStep<T>(Task<T> task) => new(task);

    // A throw, a cancellation or another actor's failure appears after the
    // await. A panic belongs to the step that was running, which it undoes.
    internal static void CommitStep(Task done)
    {
        if (TaskScheduler.Current is not Frame frame || !frame.Running) return;
        if (done.IsFaulted && done.Exception!.InnerException is not (GuestThrowSignal or OperationCanceledException or
            SourceActorFailureException)) return;
        frame.Owner.CommitTurn();
    }

    /// <summary>One live receive or lifecycle hook. C# captures this scheduler
    /// at each await, so a timer or I/O completion can only post a resumption
    /// to the mailbox.</summary>
    private sealed class Frame(SourceMailActorRef owner, SourceLocalActorContext context,
        Action<ActorContext>? completed) : TaskScheduler
    {
        [ThreadStatic] private static Frame? s_running;
        internal Action<ActorContext>? Completed { get; } = completed;
        internal Task Entry { get; set; } = null!;
        internal Task? Body { get; set; }
        internal SourceMailActorRef Owner => owner;
        internal bool Retired { get; set; }

        internal bool Running => s_running == this;
        internal void Hold() { if (s_running == this) owner._holder = this; }

        internal void RunTurn(ActorContext turn, Task segment)
        {
            Frame? prior = s_running;
            s_running = this;
            context.Actor = turn;
            try
            {
                if (segment == Entry) segment.RunSynchronously(this);
                else if (!TryExecuteTask(segment)) throw new InvalidOperationException("Actor segment already ran");
            }
            finally { s_running = prior; }
        }

        protected override void QueueTask(Task task)
        {
            lock (owner._gate)
            {
                // An ended incarnation never runs its suspended segments.
                if (owner._ended) return;
                long id = owner._nextResume++;
                byte[] bytes = new byte[9];
                bytes[0] = (byte)Token.Resume;
                BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(1), id);
                owner._resumes.Add(id, (this, task));
                try { owner._runtime.PostHostMessage(owner._actor, bytes); }
                catch { owner._resumes.Remove(id); throw; }
            }
        }

        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) =>
            !taskWasPreviouslyQueued && s_running == this && TryExecuteTask(task);
        protected override IEnumerable<Task>? GetScheduledTasks() => null;
    }
}
