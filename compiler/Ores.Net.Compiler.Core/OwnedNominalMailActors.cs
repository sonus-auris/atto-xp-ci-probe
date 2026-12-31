namespace Ores.Net.Compiler;

public static partial class OresStructuredParser
{
    private sealed partial class NominalSourceReader
    {
        // General actors: receive(ActorMail<T>) with plain send. The request and
        // stage profiles declare receives/sends/emits; HTTP actors use http.claim.
        private static readonly NominalType SendAckType = new("$SendAck");
        private static readonly NominalType SendErrorType = new("$SendError");
        private readonly HashSet<string> mailActorKeys = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (SourceScope Scope, int At)> forwardActors = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Dictionary<string, Method>> mailHelpers = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Class> attachedStates = new(StringComparer.Ordinal);
        private bool InMailActor => method?.ActorKey is { } key && mailActorKeys.Contains(key);

        // Names are collected before bodies, so actors may refer to each other
        // and an out-of-line method or state block may precede its actor.
        private void DiscoverMailActors()
        {
            foreach (SourceScope scope in sourceScopes)
            {
                SwitchScope(scope);
                for (int at = 0; at + 2 < tokens.Count; at++)
                {
                    if (tokens[at].Text == "module" && at > 0 && tokens[at - 1].Text is "define" or "pub" &&
                        tokens[at + 2].Text == "as") scope.ModuleName ??= tokens[at + 1].Text;
                    if (tokens[at].Text != "define") continue;
                    int cursor = at + 1;
                    if (tokens[cursor].Text == "pub") cursor++;
                    if (IsMailActorDeclaration(cursor, out int name)) mailActorKeys.Add(scope.Canonical(tokens[name].Text));
                }
            }
        }

        private bool IsMailActorDeclaration(int cursor, out int name)
        {
            if (tokens[cursor].Text is "isolated" or "shared" or "serial") cursor++;
            name = cursor + 1;
            if (cursor + 2 >= tokens.Count || tokens[cursor].Text != "actor") return false;
            int body = cursor + 2;
            if (tokens[body].Text == "receives")
                while (body + 1 < tokens.Count && tokens[body].Text is not ("as" or "sends" or "emits" or "{" or ";")) body++;
            if (tokens[body].Text != "as") return false;
            bool http = false, mail = false, text = false;
            int nested = 0;
            for (int at = body + 1; at + 5 < tokens.Count; at++)
            {
                string word = tokens[at].Text;
                if (word == "{") nested++;
                else if (word == "}") nested--;
                else if (nested == 0 && word is "end" or "define") break;
                if (word == "http" && tokens[at + 1].Text == ".") http = true;
                if (nested == 0 && word == "receive" && tokens[at + 1].Text == "(" && tokens[at + 2].Text == "ActorMail" &&
                    tokens[at + 3].Text == "<")
                {
                    mail = tokens[at + 4].Text != "HttpRequest";
                    text = tokens[at + 4].Text is "String" or "string" && tokens[at + 5].Text == ">";
                }
            }
            // ActorMail<String> is also the older HTTP claim ticket.
            return mail && !(text && (http || sourceScopes.Any(scope => scope.Tokens.Any(token => token.Text == "HttpHandler") ||
                Enumerable.Range(0, Math.Max(0, scope.Tokens.Count - 2)).Any(at => scope.Tokens[at].Text == "http" && scope.Tokens[at + 1].Text == "."))));
        }

        private Dictionary<string, Method> MailHelpers(string key)
        {
            if (!mailHelpers.TryGetValue(key, out var helpers)) mailHelpers.Add(key, helpers = new(StringComparer.Ordinal));
            return helpers;
        }

        private void AddMailHelper(string key, string actor, Method helper)
        {
            if (helper.Name is "receive" or "on_start" or "init" or "tear_down" or "handle_state")
                throw Error("ACTOR", "reserved actor member " + helper.Name);
            if (helper.Suspend && helper.Parameters.Any(parameter => parameter.Mode is ParameterMode.Borrow or ParameterMode.MutBorrow))
                throw Error("BORROW", "suspending actor method requires copied or transferred parameters");
            if (!MailHelpers(key).TryAdd(helper.Name, helper with { Name = "actor_" + actor + "_helper_" + helper.Name, ActorHelper = true }))
                throw Error("DUPLICATE", "actor method " + helper.Name);
        }

        private void ReadForwardActor()
        {
            if (Current.Text is "isolated" or "shared" or "serial") index++;
            Expect("actor");
            int at = index;
            forwardActors.TryAdd(currentScope.Canonical(Name()), (currentScope, at));
            Expect(";");
        }

        // mtd (Counter self) name(...), mtd (self: Counter) and mtd (mut self: Counter).
        private void ReadAttachedActorMethod(bool suspend)
        {
            Expect("(");
            bool mutable = Take("mut");
            string key, actor;
            if (Take("self"))
            {
                Expect(":"); mutable |= Take("mut");
                actor = Current.Text; key = NominalName();
            }
            else
            {
                actor = Current.Text; key = NominalName();
                mutable |= Take("mut");
                Expect("self");
            }
            Expect(")");
            if (!mailActorKeys.Contains(key))
                throw Error(forwardActors.ContainsKey(key) ? "UNLINKED" : "ACTOR", "method receiver is not a defined actor: " + actor);
            Method helper = ReadMethod(null, false, suspend: suspend, actorKey: key);
            // The receiver mode is the state authority of an out-of-line method.
            AddMailHelper(key, actor, helper with { StateRead = true, StateWrite = mutable });
        }

        private void ReadAttachedActorState()
        {
            Expect("on"); Expect("actor");
            string actor = Current.Text, key = NominalName();
            Expect("as");
            if (!mailActorKeys.Contains(key)) throw Error("UNLINKED", "state owner is not a defined actor: " + actor);
            Expect("{");
            Class state = NewMailState(actor);
            while (!Take("}")) ReadMailStateField(state);
            if (!attachedStates.TryAdd(key, state)) throw Error("DUPLICATE", "actor state " + actor);
        }

        private Class NewMailState(string actor) =>
            new(currentScope.Canonical("state_" + actor), currentScope.Unit.Identity, false, actorState: true) { NativeState = true };

        private void ReadMailStateField(Class state)
        {
            bool mutable = Take("let");
            if (!mutable) Expect("val");
            NominalType type = ReadType();
            if (!type.Scalar && !type.Enum && !type.Targets && !IsMailActorReference(type))
                throw Error("STATE", "actor state supports int, bool, String, enum, ActorRef and ActorTargets fields in this version");
            if (type.Targets && mutable) throw Error("STATE", "an ActorTargets field is val");
            string field = Name();
            string initial;
            if (Take("=") || Take(":"))
            {
                if (type.ActorReference || type.Targets) throw Error("STATE", "actor reference state is assigned in init or on_start");
                initial = FieldDefault(type);
            }
            else initial = "default!";
            Expect(";");
            if (state.Fields.Any(existing => existing.Name == field)) throw Error("DUPLICATE", "state field " + field);
            state.Fields.Add(new Field(field, type, true, mutable, false, initial));
        }

        private bool IsMailActorReference(NominalType type) =>
            type.ActorReference && mailActorKeys.Contains(type.Name["ActorRef:".Length..]);

        private void ReadMailActor(bool isPublic)
        {
            bool isolated = Take("isolated");
            bool serial = !isolated && Take("serial");
            if (!isolated && !serial) Take("shared");
            Expect("actor");
            string name = Name(), key = currentScope.Canonical(name);
            NominalType? receives = Take("receives") ? ReadType() : null;
            Expect("as");
            Class? state = null;
            Method? init = null, start = null, receive = null, tearDown = null;
            while (!Take("end"))
            {
                if (Current.Text is "let" or "val") ReadMailStateField(state ??= NewMailState(name));
                else if (Take("state"))
                {
                    if (state is not null) throw Error("DUPLICATE", "actor state " + name);
                    state = NewMailState(name);
                    Expect("{");
                    while (!Take("}")) ReadMailStateField(state);
                }
                else
                {
                    Take("private");
                    bool suspend = Take("susp") || Take("suspends") || Take("async");
                    if (!Take("fnc")) Take("mtd");
                    string member = Current.Text;
                    bool hook = member is "init" or "on_start" or "tear_down";
                    Method declaration = ReadMethod(null, false, suspend: suspend, actorKey: key, actorHook: hook);
                    if (member == "receive")
                    {
                        if (receive is not null) throw Error("DUPLICATE", "actor receive");
                        receive = declaration with { Name = "actor_" + name + "_receive" };
                    }
                    else if (hook)
                    {
                        if (!declaration.Result.Void || member != "init" && declaration.Parameters.Count != 0 ||
                            declaration.Parameters.Any(parameter => !parameter.Type.Copy))
                            throw Error("ACTOR", "actor lifecycle hook signature is invalid");
                        ref Method? slot = ref start;
                        if (member == "init") slot = ref init;
                        if (member == "tear_down") slot = ref tearDown;
                        if (slot is not null) throw Error("DUPLICATE", "actor lifecycle hook " + member);
                        slot = declaration with { Name = "actor_" + name + "_" + member };
                    }
                    else AddMailHelper(key, name, declaration);
                }
            }
            if (receive is null || receive.Parameters.Count != 1 || receive.Parameters[0].Type.Name != "ActorMail" || !receive.Result.Void)
                throw Error("ACTOR", "receive requires one ActorMail<T> parameter and a void result");
            NominalType message = receive.Parameters[0].Type.Argument!;
            if (receives is not null && receives != message) throw Error("TYPE", "receive does not match the declared receives type");
            var messages = Alternatives(message).ToDictionary(type => type, _ => Void);
            if (!localActors.TryAdd(key, new LocalActor(key, currentScope.Unit.Identity, isPublic, isolated, false,
                messages, state, init, receive, tearDown, MailHelpers(key), Mail: message, Serial: serial, Start: start)))
                throw Error("DUPLICATE", "actor " + name);
            usesLocalActors = true;
        }

        private void FinishMailActors()
        {
            foreach (var (key, forward) in forwardActors)
            {
                if (localActors.ContainsKey(key) || httpActors.ContainsKey(key)) continue;
                SwitchScope(forward.Scope, forward.At);
                throw Error("UNLINKED", "declared actor has no definition: " + key);
            }
            foreach (LocalActor declared in localActors.Values.Where(actor => actor.Mail is not null).ToArray())
            {
                LocalActor actor = declared;
                SwitchScope(sourceByIdentity[actor.Unit], actor.Receive.BodyStart);
                if (attachedStates.TryGetValue(actor.Key, out Class? attached))
                {
                    if (actor.State is not null) throw Error("DUPLICATE", "actor has inline and attached state");
                    localActors[actor.Key] = actor = actor with { State = attached };
                }
                if (actor.State is { } state)
                {
                    if (!classes.TryAdd(state.Name, state)) throw Error("DUPLICATE", "actor state " + state.Name);
                    localActors[actor.Key] = actor = actor with { InitAssigned = AssignedFields(actor.Init, state) };
                    foreach (Field field in state.Fields.Where(field => field.Default == "default!" && !actor.InitAssigned!.Contains(field.Name)))
                        if (actor.Start is null || !AssignedFields(actor.Start, state).Contains(field.Name))
                            throw Error("INIT", "actor state field needs a value from its declaration, init or on_start: " + field.Name);
                    if (state.Fields.Any(field => actor.Helpers.ContainsKey(field.Name)))
                        throw Error("DUPLICATE", "actor state field and method share a name");
                }
                foreach (NominalType message in actor.Contracts.Keys)
                {
                    ValidateType(message);
                    ValidateActorTransfer(message);
                }
                foreach (Method member in actor.Helpers.Values.Append(actor.Init).Append(actor.Start).Append(actor.TearDown).OfType<Method>())
                    ValidateSignature(member);
            }
        }

        private IEnumerable<Method> MailActorMethods() => localActors.Values.Where(actor => actor.Mail is not null)
            .SelectMany(actor => actor.Helpers.Values.Append(actor.Receive).Append(actor.Init).Append(actor.Start).Append(actor.TearDown).OfType<Method>());

        private Value ReadMailSpawn(LocalActor actor, bool awaitOperand)
        {
            if (inStateGuard) throw Error("EFFECT", "actor spawn cannot run under a state guard");
            spawnArguments = true;
            string args = Arguments(actor.Init?.Parameters ?? []);
            var options = ReadSpawnOptions(stage: false);
            if (options.Explicit || options.MailboxCapacity != 0)
                args += (args.Length == 0 ? "" : ", ") + $"supervised: {(options.Explicit ? "true" : "false")}, mailboxCapacity: {options.MailboxCapacity}";
            NominalType reference = LocalActorReference(actor.Key);
            string code = $"NominalProgram.{SpawnIdentifier(actor.Key)}({args})";
            // spawn returns at once; await spawn also waits for the start hook.
            return awaitOperand
                ? new Value(new NominalType("Future", reference), Access.Owned,
                    FutureExpression(reference, $"SourceHttpEnvironment.ReadyAsync({code})"), Writable: true)
                : new Value(reference, Access.Value, code);
        }

        private Value MailActorReferenceMember(Value receiver, LocalActor actor, string member)
        {
            if (member is "get_ready" or "get_done")
            {
                Expect("("); Expect(")");
                return new Value(new NominalType("Future", Void), Access.Owned,
                    receiver.Code + (member == "get_ready" ? ".GetReady()" : ".GetDone()"));
            }
            if (member != "send")
                throw Error(actor.State?.Fields.Any(field => field.Name == member) == true ? "PRIVATE" : "ACTOR",
                    "actor state and methods are not reachable through a reference: " + member);
            if (inStateGuard) throw Error("EFFECT", "actor send cannot run under a state guard");
            if (InMailActorInit) throw Error("STATE", "init cannot send");
            Expect("(");
            Value message = Expression(expected: actor.Mail!.Name == "Union" ? null : actor.Mail);
            if (!actor.Contracts.ContainsKey(message.Type))
                throw Error("TYPE", "message does not match ActorMail<T> of the receiving actor");
            message = CheckArgument(message, message.Type, message.Type.Copy ? ParameterMode.Value : ParameterMode.ImplicitTake);
            Expect(")");
            evaluatedEffects++;
            return new Value(new NominalType("Result", SendAckType, SendErrorType), Access.Owned,
                $"GuestMailActors.Send<{TypeCode(message.Type)}>({receiver.Code}, {message.Code})", Writable: true);
        }

        private Value MailActorSelfMember(string member)
        {
            LocalActor actor = localActors[method!.ActorKey!];
            if (member == "handle_state") return StateGuard();
            if (actor.Helpers.TryGetValue(member, out Method? helper)) return CallLocalActorHelper(helper);
            if (actor.State?.Fields.Find(field => field.Name == member) is { } sealedField)
            {
                if (sealedField.Type.Targets) return Broadcast(actor, sealedField);
                throw Error("SEALED", "actor state is accessible only through self.handle_state: " + member);
            }
            throw Error("ACTOR", "unknown actor member " + member);
        }

        // Plain assignments are accepted in actor code, as chapter 05 writes them.
        private bool AtPlainAssignment()
        {
            int cursor = index;
            while (cursor + 2 < tokens.Count && tokens[cursor + 1].Text == ".") cursor += 2;
            return cursor + 2 < tokens.Count && (tokens[cursor + 1].Text is "=" or "<-" or "++" or "--" ||
                tokens[cursor + 1].Text is "+" or "-" && tokens[cursor + 2].Text == "=");
        }

        private bool ReadResultMatch(Value outcome, int indentation)
        {
            outcome = ConsumeIntrinsicReceiver(outcome);
            Expect("over");
            string result = "__result_match_" + nextBinding++;
            Line(indentation, $"var {result} = {outcome.Code};");
            var before = LiveBindings();
            Dictionary<Binding, BindingLiveness>? merged = null;
            var variants = new HashSet<string>(StringComparer.Ordinal);
            bool allReturn = true;
            while (Take("on") || Take("is"))
            {
                Restore(before);
                if (!(Current.Text is "Ok" or "Err") || !variants.Add(Current.Text))
                    throw Error("MATCH", "Result match requires one Ok and one Err arm");
                bool ok = Current.Text == "Ok";
                index++;
                NominalType payload = ok ? outcome.Type.Argument! : outcome.Type.Error!;
                string? binder = null;
                if (Take("(")) { if (!Take("_")) binder = Name(); Expect(")"); }
                if (binder is not null && payload.Void) throw Error("MATCH", "a void Ok has no value to bind");
                Expect("->"); Expect("{");
                Line(indentation, $"{(variants.Count == 1 ? "if" : "else if")} ({result}.{(ok ? "IsOk" : "IsErr")}())");
                Line(indentation, "{");
                scopes.Add(new Dictionary<string, Binding>(StringComparer.Ordinal));
                if (binder is not null)
                {
                    Binding bound = Bind(binder, payload, owner: payload.Owned, mutable: false, writable: false);
                    Line(indentation + 1, $"{TypeCode(payload)} {bound.Code} = {result}.{(ok ? "Unwrap" : "UnwrapErr")}();");
                }
                bool returns = Statements(indentation + 1, "}");
                Expect("}"); LeaveScope(); Line(indentation, "}");
                if (!returns)
                {
                    allReturn = false;
                    var after = LiveBindings();
                    if (merged is null) merged = after;
                    else { Join(merged, after); merged = LiveBindings(); }
                }
                Take(",");
            }
            Expect("end"); Take(";");
            if (variants.Count != 2) throw Error("MATCH", "Result match requires Ok and Err");
            Line(indentation, "else throw new InvalidOperationException(\"Consumed Result\");");
            Restore(merged ?? before);
            return allReturn;
        }

        private void EmitMailState(Class state)
        {
            string type = TypeIdentifier(state.Name);
            Line(0, $"internal sealed class {type} : SourceActorState");
            Line(0, "{");
            Line(1, $"internal {type}(SourceLocalActorContext context) : base(context, {state.Fields.Count})");
            Line(1, "{");
            foreach (Field field in state.Fields.Where(field => field.Default != "default!"))
                Line(2, $"{FieldIdentifier(field.Name)} = {field.Default};");
            Line(2, "EndConstruction();");
            Line(1, "}");
            string text = string.Join(" or ", state.Fields.Select((field, at) => (field, at))
                .Where(item => StoredAsText(item.field.Type)).Select(item => item.at));
            Line(1, $"protected override bool IsText(int field) => {(text.Length == 0 ? "false" : "field is " + text)};");
            for (int at = 0; at < state.Fields.Count; at++)
            {
                NominalType fieldType = state.Fields[at].Type;
                if (fieldType.Enum)
                {
                    bool plain = EnumOf(fieldType).Plain;
                    Line(1, $"internal {TypeCode(fieldType)} {FieldIdentifier(state.Fields[at].Name)} {{ " + (plain
                        ? $"get => new(ReadInt({at})); set => WriteInt({at}, value.Tag); }}"
                        : $"get => {TypeCode(fieldType)}.Decode(ReadText({at})); set => WriteText({at}, value.Encode()); }}"));
                    continue;
                }
                string kind = fieldType.Targets ? "Targets" : fieldType == Int ? "Int" : fieldType == Bool ? "Bool" : fieldType == Text ? "Text" : "Actor";
                Line(1, $"internal {TypeCode(fieldType)} {FieldIdentifier(state.Fields[at].Name)} {{ get => Read{kind}({at}); set => Write{kind}({at}, value); }}");
            }
            Line(0, "}");
        }

        private bool StoredAsText(NominalType type) => type == Text || type.Targets || type.Enum && !EnumOf(type).Plain;

        private static string FactoryIdentifier(string key) => "Factory_" + key;
        private static string ReserveIdentifier(string key) => "Reserve_" + key;
        private bool InMailActorInit => InMailActor && method!.ActorHook && localActors[method.ActorKey!].Init == method;

        // The state fields a hook assigns through `s.field = value`.
        private HashSet<string> AssignedFields(Method? hook, Class state)
        {
            var assigned = new HashSet<string>(StringComparer.Ordinal);
            if (hook is null) return assigned;
            List<Token> source = sourceByIdentity[hook.Unit].Tokens;
            for (int at = hook.BodyStart; at + 2 < hook.BodyEnd; at++)
                if (source[at].Text == "." && source[at + 2].Text is "=" or "<-" &&
                    state.Fields.Any(field => field.Name == source[at + 1].Text && field.Default == "default!"))
                    assigned.Add(source[at + 1].Text);
            return assigned;
        }

        // on_start runs after init, so it finds those fields set.
        private void SeedMailInitialization(Method declaration)
        {
            if (InMailActor && localActors[declaration.ActorKey!] is { InitAssigned: { } assigned } actor && actor.Start == declaration)
                localActorInitialized.UnionWith(assigned);
        }

        private Field? InitialField(Value place) => InMailActor && InLocalActorInit && inStateGuard && place.Binding is { Writable: true } root &&
            localActors[method!.ActorKey!] is { State: { } state } actor && root.Type.Name == state.Name && place.Path.StartsWith('.') &&
            state.Fields.Find(field => field.Name == place.Path[1..]) is { Default: "default!" } field &&
            (InMailActorInit || !actor.InitAssigned!.Contains(field.Name)) ? field : null;

        // A val field takes its one value in the hook that initializes it.
        private bool InitializesFixedField(Value place)
        {
            if (InitialField(place) is not { Rebind: false } field) return false;
            if (loops.Count != 0 || localActorInitialized.Contains(field.Name))
                throw Error("INIT", "val state field is assigned more than once: " + field.Name);
            return true;
        }

        // A field that on_start initializes keeps its stored value after a restart.
        private bool SkippedAfterRestart(Value place) => !InMailActorInit &&
            InitialField(place) is { } field && !localActorInitialized.Contains(field.Name);

        private void EmitMailSpawner(LocalActor actor)
        {
            Parameter[] formals = (actor.Init?.Parameters ?? []).ToArray();
            string signature = string.Concat(formals.Select(formal => $"{TypeCode(formal.Type)} {BindingIdentifier(formal.Name)}, "));
            string arguments = string.Concat(formals.Select(formal => BindingIdentifier(formal.Name) + ", "));
            string state = actor.State is null ? "" : "actorState, ";
            bool Async(Method hook) => hook.Suspend || parksForOutput.Contains(hook);
            bool asyncStart = actor.Init is { } first && Async(first) || actor.Start is { } second && Async(second);
            string identity = $"ActorKind.{(actor.Isolated ? "Private" : "Shared")}, \"{actor.Receive.Name["actor_".Length..^"_receive".Length]}\", {(actor.Serial ? "true" : "false")}";
            Line(1, $"internal static SourceMailActorRef {SpawnIdentifier(actor.Key)}({signature}bool supervised = false, int mailboxCapacity = 0) =>");
            Line(2, $"SourceHttpEnvironment.SpawnMailActor({identity}, {FactoryIdentifier(actor.Key)}({arguments.TrimEnd(',', ' ')}), supervised, mailboxCapacity);");
            if (usesTargets)
                Line(1, $"internal static SourceMailActorSlot {ReserveIdentifier(actor.Key)}() => SourceHttpEnvironment.ReserveMailActor({identity});");
            Line(1, $"internal static Func<SourceLocalActorContext, Task<SourceMailActorBehavior>> {FactoryIdentifier(actor.Key)}({signature.TrimEnd(',', ' ')}) =>");
            Line(2, $"{(asyncStart ? "async " : "")}context =>");
            Line(2, "{");
            if (actor.State is { } storage) Line(3, $"var actorState = new {TypeIdentifier(storage.Name)}(context);");
            // init runs once per actor; a restart keeps the stored state.
            if (actor.Init is { } init)
                Line(3, $"if (!context.Restarted) {(Async(init) ? "await " : "")}{CallableCode(init)}({state}{arguments}context);");
            if (actor.Start is { } start) Line(3, $"{(Async(start) ? "await " : "")}{CallableCode(start)}({state}context);");
            if (actor.State is not null) Line(3, "actorState.RequireInitialized(context);");
            string Handler(Method target, string argument) => Async(target)
                ? $"{argument} => {CallableCode(target)}({state}{argument})"
                : $"{argument} => {{ {CallableCode(target)}({state}{argument}); return Task.CompletedTask; }}";
            string behavior = $"new SourceMailActorBehavior({Handler(actor.Receive, "mail")}, {(actor.State is null ? "null" : "actorState")}" +
                (actor.TearDown is { } teardown ? ", " + Handler(teardown, "ending") : "") + ")";
            Line(3, asyncStart ? $"return {behavior};" : $"return Task.FromResult({behavior});");
            Line(2, "};");
        }

        // `Ok(n)` is the exit code. `Err` ends the program with a failure.
        private void EmitResultMain(Method entry)
        {
            bool suspends = entry.Suspend || parksForOutput.Contains(entry);
            string call = $"{(suspends ? "await " : "")}{CallableCode(entry)}({(parksForOutput.Contains(entry) ? "null" : "")})";
            string run = usesProcessIo ? "RunProcessAsync" : "RunActorProgramAsync";
            string options = !usesProcessIo ? "" : (usesOutboundHttp ? ", outboundHttp: true" : "") + (usesNetwork ? ", tcpNetwork: true" : "");
            Line(1, $"public static async Task<long> RunAsync() => await SourceHttpEnvironment.{run}(async () =>");
            Line(1, "{");
            Line(2, $"var outcome = {call};");
            Line(2, $"if (outcome.IsOk()) return {(entry.Result.Argument!.Void ? "0L" : "outcome.Unwrap()")};");
            Line(2, "await SourceHttpEnvironment.ErrorLineAsync(\"main returned an error\");");
            Line(2, "return 1L;");
            Line(1, $"}}{options});");
        }

        private void EmitMailActorCoreTypes() => output.AppendLine("""
            internal static class GuestMailActors
            {
                internal static GuestResult<SourceSendAck, SourceSendError> Send<T>(SourceMailActorRef actor, T message) where T : notnull
                {
                    var outcome = actor.Send(message);
                    return outcome.Error is { } error ? GuestResult<SourceSendAck, SourceSendError>.Err(error)
                        : GuestResult<SourceSendAck, SourceSendError>.Ok(outcome.Value);
                }
            }
            """);
    }
}
