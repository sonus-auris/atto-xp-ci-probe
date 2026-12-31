using System.Globalization;
using System.Text;

namespace Ores.Net.Compiler;

public static partial class OresStructuredParser
{
    private sealed partial class NominalSourceReader
    {
        // Nominal enums: `define enum Msg { Run { id: int }, Stop }`, qualified
        // construction, equality, and exhaustive `match ... over on ...`. An
        // enum value is an immutable copy; it becomes one readonly struct.
        private const string EnumPrefix = "Enum:", CasePrefix = "EnumCase:";
        private const int MaximumEnumFields = 31;
        private sealed record EnumVariant(string Name, IReadOnlyList<(string? Name, NominalType Type)> Fields);
        private sealed class EnumDeclaration(string key, string unit, bool isPublic)
        {
            internal string Key { get; } = key;
            internal string Unit { get; } = unit;
            internal bool Public { get; } = isPublic;
            internal List<EnumVariant> Variants { get; } = [];
            internal bool Plain => Variants.All(variant => variant.Fields.Count == 0);
        }
        private readonly Dictionary<string, EnumDeclaration> enums = new(StringComparer.Ordinal);

        private static string EnumIdentifier(string key) => "Enum_" + key;
        private static string EnumField(int variant, int field) =>
            "F" + variant.ToString(CultureInfo.InvariantCulture) + "_" + field.ToString(CultureInfo.InvariantCulture);
        private EnumDeclaration EnumOf(NominalType type) => enums[type.Name[(type.Name.IndexOf(':') + 1)..]];

        private bool AtEnumDeclaration(int at) => tokens[at].Text == "enum" && at + 2 < tokens.Count &&
            tokens[at + 2].Text is "{" or "as";

        /// <summary>The enum a name selects in this unit; a declared name hides a built-in one.</summary>
        private EnumDeclaration? FindEnum(string name) =>
            enums.TryGetValue(currentScope.Canonical(name), out EnumDeclaration? own) ? own :
            !classes.ContainsKey(currentScope.Canonical(name)) && enums.TryGetValue(name, out EnumDeclaration? builtIn) ? builtIn : null;

        // Enums are read before other declarations, so actor state and message
        // types can name an enum that is declared later or in another unit.
        private void DiscoverEnums()
        {
            var found = new List<(SourceScope Scope, int At, EnumDeclaration Declared)>();
            foreach (SourceScope scope in sourceScopes)
            {
                SwitchScope(scope);
                for (int at = 0; at + 3 < tokens.Count; at++)
                {
                    if (tokens[at].Text != "define") continue;
                    int cursor = at + 1;
                    bool isPublic = at > 0 && tokens[at - 1].Text == "pub";
                    if (tokens[cursor].Text == "pub") { isPublic = true; cursor++; }
                    if (!AtEnumDeclaration(cursor)) continue;
                    index = cursor + 1;
                    string name = Name();
                    var declared = new EnumDeclaration(scope.Canonical(name), scope.Unit.Identity, isPublic);
                    if (name is "Ack" or "SendError" or "ActorTargets" or "ActorTargetsBuilder" or "ActorSlot" or "DeliveryReport" ||
                        !enums.TryAdd(declared.Key, declared)) throw Error("DUPLICATE", "enum name " + name);
                    found.Add((scope, index, declared));
                }
            }
            foreach (var (scope, at, declared) in found)
            {
                SwitchScope(scope, at);
                ReadEnumVariants(declared);
            }
            foreach (var (scope, at, declared) in found)
            {
                SwitchScope(scope, at);
                RequireFiniteEnum(declared, []);
            }
        }

        private void RequireFiniteEnum(EnumDeclaration declared, HashSet<string> outer)
        {
            if (!outer.Add(declared.Key)) throw Error("TYPE", "an enum cannot contain itself");
            foreach (var (_, type) in declared.Variants.SelectMany(variant => variant.Fields))
                if (type.Enum) RequireFiniteEnum(EnumOf(type), outer);
            outer.Remove(declared.Key);
        }

        private void ReadEnumVariants(EnumDeclaration declared)
        {
            bool braces = Take("{");
            if (!braces) Expect("as");
            string close = braces ? "}" : "end";
            var tags = new HashSet<string>(StringComparer.Ordinal);
            int fieldCount = 0;
            while (!Take(close))
            {
                string name = Name();
                var fields = new List<(string? Name, NominalType Type)>();
                NominalType FieldType()
                {
                    NominalType type = ReadSingleType();
                    if (!type.Scalar && !type.Enum || ++fieldCount > MaximumEnumFields)
                        throw Error("TYPE", "enum fields are int, bool, String or another enum");
                    return type;
                }
                if (Take("{"))
                {
                    while (!Take("}"))
                    {
                        string field = Name();
                        Expect(":");
                        if (fields.Any(known => known.Name == field)) throw Error("DUPLICATE", "enum field " + field);
                        fields.Add((field, FieldType()));
                        if (!Take(",") && Current.Text != "}") throw Error("SYNTAX", "enum fields are separated by commas");
                    }
                }
                else if (!braces && Take(":")) fields.Add((null, FieldType()));
                if (!braces && Take("="))
                {
                    if (!ReadInteger(Take("-"), out string? tag)) throw Error("TYPE", "enum tag must be an integer literal");
                    if (!tags.Add(tag!)) throw Error("DUPLICATE", "enum tag " + tag);
                }
                if (declared.Variants.Any(known => known.Name == name)) throw Error("DUPLICATE", "enum variant " + name);
                declared.Variants.Add(new EnumVariant(name, fields));
                if (declared.Variants.Count > 256) throw Error("LIMIT", "enum variants");
                if (!Take(",") && braces && Current.Text != close) throw Error("SYNTAX", "enum variants are separated by commas");
            }
            if (declared.Variants.Count == 0) throw Error("TYPE", "enum requires a variant");
        }

        private void SkipEnumDeclaration()
        {
            Expect("enum"); Name();
            if (Take("as")) { while (!Take("end")) index++; return; }
            Expect("{");
            for (int nested = 1; nested != 0; index++)
                nested += Current.Text == "{" ? 1 : Current.Text == "}" ? -1 : 0;
        }

        // `Msg.Stop`, `Msg.Stop()`, `Msg.Count(7)` or `Msg.Run { id: 7 }`, after the enum name.
        // A constant is a state initializer: its fields are literals.
        private Value EnumLiteral(EnumDeclaration declared, bool constant = false)
        {
            if (declared.Unit != currentScope.Unit.Identity && !declared.Public) throw Error("VISIBILITY", "private enum");
            Expect(".");
            string name = Name();
            int variant = declared.Variants.FindIndex(known => known.Name == name);
            if (variant < 0) throw Error("TYPE", "unknown enum variant " + name);
            var fields = declared.Variants[variant].Fields;
            var values = new List<string>();
            var supplied = new HashSet<int>();
            string Field(int at)
            {
                NominalType type = fields[at].Type;
                if (constant) return FieldDefault(type);
                Value value = Expression(expected: type);
                RequireType(value, type);
                return value.Code;
            }
            if (fields.Count != 0 && fields[0].Name is null) { Expect("("); values.Add(EnumField(variant, 0) + " = " + Field(0)); supplied.Add(0); Expect(")"); }
            else if (fields.Count == 0) { if (Take("(")) Expect(")"); }
            else
            {
                Expect("{");
                while (!Take("}"))
                {
                    string field = Name();
                    Expect(":");
                    int at = -1;
                    for (int i = 0; i < fields.Count; i++) if (fields[i].Name == field) at = i;
                    if (at < 0) throw Error("TYPE", "unknown enum field " + field);
                    if (!supplied.Add(at)) throw Error("DUPLICATE", "enum field " + field);
                    // An object initializer keeps source evaluation order.
                    values.Add(EnumField(variant, at) + " = " + Field(at));
                    if (!Take(",") && Current.Text != "}") throw Error("SYNTAX", "enum fields are separated by commas");
                }
            }
            if (supplied.Count != fields.Count) throw Error("TYPE", $"enum variant {name} field count");
            string code = $"new {EnumIdentifier(declared.Key)}({variant.ToString(CultureInfo.InvariantCulture)}L)";
            return new Value(new NominalType(EnumPrefix + declared.Key), Access.Value,
                values.Count == 0 ? code : $"({code} {{ {string.Join(", ", values)} }})");
        }

        private void EmitEnums()
        {
            foreach (EnumDeclaration declared in enums.Values)
            {
                string type = EnumIdentifier(declared.Key);
                var fields = declared.Variants.SelectMany((variant, at) => variant.Fields.Select((field, place) =>
                    (Code: EnumField(at, place), field.Type, Variant: at))).ToArray();
                Line(0, $"internal readonly record struct {type}(long Tag)");
                Line(0, "{");
                foreach (var field in fields)
                    Line(1, $"internal {TypeCode(field.Type)} {field.Code} {{ get; init; }}{(field.Type == Text ? " = \"\";" : "")}");
                if (!declared.Plain)
                {
                    Line(1, "internal void Write(StringBuilder cells)");
                    Line(1, "{");
                    Line(2, "GuestCells.Write(cells, Tag);");
                    foreach (var field in fields)
                        Line(2, $"if (Tag == {field.Variant}L) " + (field.Type.Enum && !EnumOf(field.Type).Plain ? $"{field.Code}.Write(cells);" :
                            $"GuestCells.Write(cells, {field.Code}{(field.Type.Enum ? ".Tag" : "")});"));
                    Line(1, "}");
                    Line(1, $"internal static {type} Read(ref ReadOnlySpan<char> cells)");
                    Line(1, "{");
                    Line(2, "long tag = GuestCells.ReadInt(ref cells);");
                    Line(2, "return tag switch");
                    Line(2, "{");
                    for (int at = 0; at < declared.Variants.Count; at++)
                    {
                        string parts = string.Join(", ", fields.Where(field => field.Variant == at).Select(field => field.Code + " = " +
                            (field.Type.Enum ? EnumOf(field.Type).Plain ? $"new {TypeCode(field.Type)}(GuestCells.ReadInt(ref cells))"
                                : $"{TypeCode(field.Type)}.Read(ref cells)"
                                : field.Type == Text ? "GuestCells.ReadText(ref cells)"
                                : "GuestCells.ReadInt(ref cells)" + (field.Type == Bool ? " != 0" : ""))));
                        Line(3, $"{at}L => new {type}(tag){(parts.Length == 0 ? "" : $" {{ {parts} }}")},");
                    }
                    Line(3, "_ => throw new InvalidOperationException(\"unknown enum value\")");
                    Line(2, "};");
                    Line(1, "}");
                    Line(1, "internal string Encode() { var cells = new StringBuilder(); Write(cells); return cells.ToString(); }");
                    Line(1, $"internal static {type} Decode(string text) {{ ReadOnlySpan<char> cells = text; return Read(ref cells); }}");
                }
                Line(0, "}");
            }
            if (enums.Values.All(declared => declared.Plain)) return;
            // `7;` for a number and `2:ab` for text.
            output.AppendLine("""
                internal static class GuestCells
                {
                    internal static void Write(StringBuilder cells, long value) =>
                        cells.Append(System.Globalization.CultureInfo.InvariantCulture, $"{value};");
                    internal static void Write(StringBuilder cells, bool value) => Write(cells, value ? 1L : 0L);
                    internal static void Write(StringBuilder cells, string value) =>
                        cells.Append(System.Globalization.CultureInfo.InvariantCulture, $"{value.Length}:").Append(value);
                    internal static long ReadInt(ref ReadOnlySpan<char> cells) => Number(ref cells, ';');
                    internal static string ReadText(ref ReadOnlySpan<char> cells)
                    {
                        int length = checked((int)Number(ref cells, ':'));
                        string value = cells[..length].ToString();
                        cells = cells[length..];
                        return value;
                    }
                    private static long Number(ref ReadOnlySpan<char> cells, char end)
                    {
                        int at = cells.IndexOf(end);
                        long value = long.Parse(cells[..at], System.Globalization.CultureInfo.InvariantCulture);
                        cells = cells[(at + 1)..];
                        return value;
                    }
                }
                """);
        }

        private static bool Matchable(NominalType type) => type.Enum || type == Int || type == Bool;

        private Value EnumCaseMember(Value receiver, string member)
        {
            EnumDeclaration declared = EnumOf(receiver.Type);
            int variant = receiver.Type.Arity;
            var fields = declared.Variants[variant].Fields;
            for (int at = 0; at < fields.Count; at++)
                if (fields[at].Name == member)
                    return new Value(fields[at].Type, Access.Value, receiver.Code + "." + EnumField(variant, at));
            throw Error("TYPE", "unknown enum field " + member);
        }

        /// <summary>Which values the arms read so far accept.</summary>
        private sealed class MatchCoverage
        {
            internal HashSet<string> Seen { get; } = new(StringComparer.Ordinal);
            internal bool Default { get; set; }
        }

        // Reads `on pattern [as name] [when guard] ->` and returns its C# condition.
        private string MatchPattern(NominalType type, string subject, MatchCoverage coverage)
        {
            if (!Take("on")) Expect("is");
            if (coverage.Default) throw Error("MATCH", "the arm `on _` must come last");
            var tests = new List<string>();
            string? covered = null;
            string Capture(NominalType captured, string name, string code)
            {
                Binding bound = Bind(name, captured, owner: false, mutable: false);
                return $"{code} is var {bound.Code}";
            }
            if (Take("_"))
            {
                if (type.Enum ? coverage.Seen.Count == EnumOf(type).Variants.Count : type == Bool && coverage.Seen.Count == 2)
                    throw Error("MATCH", "the arm `on _` can never run");
            }
            else if (!type.Enum)
            {
                covered = type == Bool ? Take("true") ? "true" : Take("false") ? "false" : null :
                    ReadInteger(Take("-"), out string? number) ? number : null;
                if (covered is null) throw Error("TYPE", "pattern does not match " + DescribeType(type));
                tests.Add($"{subject} == {covered}");
            }
            else
            {
                EnumDeclaration declared = EnumOf(type);
                string name = Name();
                while (Take("."))
                {
                    if (currentScope.Imports.TryGetValue(name, out ResolvedSourceImport? imported) && imported.Import.Kind == "module")
                    {
                        name = Name();
                        if (sourceByIdentity[imported.TargetIdentity].Canonical(name) != declared.Key) throw Error("TYPE", "pattern names another enum");
                        Expect(".");
                    }
                    else if (FindEnum(name) != declared) throw Error("TYPE", "pattern names another enum");
                    name = Name();
                }
                int variant = declared.Variants.FindIndex(known => known.Name == name);
                if (variant < 0) throw Error("MATCH", "unknown enum variant " + name);
                covered = name;
                tests.Add($"{subject}.Tag == {variant.ToString(CultureInfo.InvariantCulture)}L");
                var fields = declared.Variants[variant].Fields;
                void Field(string? field, string binder)
                {
                    for (int at = 0; at < fields.Count; at++)
                        if (fields[at].Name == field) { tests.Add(Capture(fields[at].Type, binder, $"{subject}.{EnumField(variant, at)}")); return; }
                    throw Error("TYPE", "unknown field in pattern " + binder);
                }
                if (Take("{"))
                {
                    while (!Take("}"))
                    {
                        string field = Name();
                        Field(field, field);
                        if (!Take(",") && Current.Text != "}") throw Error("SYNTAX", "pattern fields are separated by commas");
                    }
                }
                else if (Take("(")) { Field(null, Name()); Expect(")"); }
                if (Take("as"))
                    tests.Add(Capture(new NominalType(CasePrefix + declared.Key, Arity: variant), Name(), subject));
            }
            bool guarded = Take("when") || Take("if");
            if (guarded)
            {
                if (covered is null) throw Error("MATCH", "the arm `on _` has no guard");
                conditionalDepth++;
                Value guard = Expression();
                conditionalDepth--;
                RequireType(guard, Bool);
                tests.Add($"({guard.Code})");
            }
            // A guarded arm may not run, so it covers nothing.
            if (covered is null) coverage.Default = true;
            else if (coverage.Seen.Contains(covered) || !guarded && !coverage.Seen.Add(covered)) throw Error("DUPLICATE", "match arm " + covered);
            Expect("->");
            return tests.Count == 0 ? "true" : string.Join(" && ", tests);
        }

        private void RequireExhaustive(NominalType type, MatchCoverage coverage)
        {
            if (!coverage.Default && !(type.Enum && coverage.Seen.Count == EnumOf(type).Variants.Count ||
                type == Bool && coverage.Seen.Count == 2))
                throw Error("EXHAUSTIVE", "match must cover every value or end with `on _`");
        }

        private const string UnreachedArm = "throw new InvalidOperationException(\"no match arm accepted the value\")";

        private bool ReadEnumMatch(Value subject, int indentation)
        {
            Expect("over");
            borrowObserver?.Unavailable("match ownership requires its typed arm graph");
            string local = "__match_" + nextBinding++;
            Line(indentation, $"var {local} = {subject.Code};");
            var before = LiveBindings();
            Dictionary<Binding, BindingLiveness>? merged = null;
            var coverage = new MatchCoverage();
            var initialized = new HashSet<string>(localActorInitialized, StringComparer.Ordinal);
            HashSet<string>? joined = null;
            bool allReturn = true, first = true;
            while (Current.Text is "on" or "is")
            {
                Restore(before);
                SetInitialized(initialized);
                scopes.Add(new Dictionary<string, Binding>(StringComparer.Ordinal));
                string condition = MatchPattern(subject.Type, local, coverage);
                Expect("{");
                Line(indentation, $"{(first ? "if" : "else if")} ({condition})");
                Line(indentation, "{");
                first = false;
                bool returns = Statements(indentation + 1, "}");
                Expect("}"); LeaveScope(); Line(indentation, "}");
                Take(",");
                if (returns) continue;
                allReturn = false;
                JoinInitialized(ref joined);
                var after = LiveBindings();
                if (merged is null) merged = after;
                else { Join(merged, after); merged = LiveBindings(); }
            }
            Expect("end"); Take(";");
            RequireExhaustive(subject.Type, coverage);
            Line(indentation, "else " + UnreachedArm + ";");
            Restore(merged ?? before);
            if (joined is not null) SetInitialized(joined);
            return allReturn;
        }

        // `match value over on A -> expression, ... end`, after `match`.
        private Value ReadMatchExpression()
        {
            borrowObserver?.Unavailable("match ownership requires its typed arm graph");
            NominalType? result = expectedExpression;
            if (Take("<")) { result = ReadType(); Expect(">"); }
            Value subject = Expression();
            if (!Matchable(subject.Type)) throw Error("MATCH", "a match expression reads an int, a bool or an enum");
            Expect("over");
            string local = "__match_" + nextBinding++;
            var before = LiveBindings();
            Dictionary<Binding, BindingLiveness>? merged = null;
            var coverage = new MatchCoverage();
            var arms = new StringBuilder();
            Value? shape = null;
            conditionalDepth++;
            while (Current.Text is "on" or "is")
            {
                Restore(before);
                scopes.Add(new Dictionary<string, Binding>(StringComparer.Ordinal));
                string condition = MatchPattern(subject.Type, local, coverage);
                Value value = Expression(expected: result);
                RequireRetainableValue(value);
                result ??= value.Type;
                RequireType(value, result);
                if (value.Type.Owned && value.Mode != Access.Owned) throw Error("OWNERSHIP", "a match arm must give a copy or a new value");
                shape ??= value;
                arms.Append(CultureInfo.InvariantCulture, $"{condition} ? {value.Code} : ");
                LeaveScope();
                Take(",");
                var after = LiveBindings();
                if (merged is null) merged = after;
                else { Join(merged, after); merged = LiveBindings(); }
            }
            conditionalDepth--;
            Expect("end");
            RequireExhaustive(subject.Type, coverage);
            Restore(merged ?? before);
            if (shape!.Type.Void) throw Error("TYPE", "a match expression needs a value; use `do match` for effects");
            return new Value(result!, result!.Owned ? Access.Owned : Access.Value,
                $"({subject.Code} is var {local} ? {arms}{UnreachedArm} : {UnreachedArm})", Writable: result.Owned && !result.Shared);
        }

        private void SetInitialized(HashSet<string> fields)
        {
            localActorInitialized.Clear();
            localActorInitialized.UnionWith(fields);
        }

        private void JoinInitialized(ref HashSet<string>? joined)
        {
            if (joined is null) joined = new(localActorInitialized, StringComparer.Ordinal);
            else joined.IntersectWith(localActorInitialized);
        }

        // Where a statement stops being evaluated exactly once: match arms,
        // conditional operands and loop headers.
        private int conditionalDepth;
        // Counts calls and other evaluated effects of the current statement.
        private int evaluatedEffects, hoistedEffects, statementIndentation;

        private bool AtEarlyReturn() => Current.Text == "?" && index + 1 < tokens.Count && tokens[index + 1].Text is
            ";" or ")" or "," or "." or "]" or "}" or "+" or "*" or "/" or "<" or ">" or "<=" or ">=" or "==" or "!=" or
            "eq" or "neq" or "&&" or "||" or "over" or "end" or "do" or "then" or "?" or ":";

        // Postfix `?`: the check runs before the statement that contains it.
        private Value EarlyReturn(Value operand, int effectsBefore)
        {
            Expect("?");
            borrowObserver?.Unavailable("early return requires its typed result edge");
            NominalType type = operand.Type, returned = method!.Result;
            if (!type.Result && !type.Option) throw Error("TYPE", "postfix ? requires a Result or Option");
            if (inStateGuard || returned.Option != type.Option || returned.Result != type.Result || type.Result && returned.Error != type.Error)
                throw Error("TYPE", "postfix ? requires a callable that returns the same error type");
            if (conditionalDepth != 0 || effectsBefore != hoistedEffects)
                throw Error("EFFECT", "bind the result of this postfix ? to a local first");
            operand = ConsumeIntrinsicReceiver(operand);
            string local = "__early_" + nextBinding++;
            Line(statementIndentation, $"var {local} = {operand.Code};");
            Line(statementIndentation, type.Result
                ? $"if ({local}.IsErr()) return {TypeCode(returned)}.Err({local}.UnwrapErr());"
                : $"if ({local}.IsNone()) return {TypeCode(returned)}.None();");
            hoistedEffects = evaluatedEffects;
            NominalType payload = type.Argument!;
            if (payload.Void) return new Value(Void, Access.Value, $"_ = {local}.Unwrap()");
            return new Value(payload, payload.Copy ? Access.Value : Access.Owned, local + ".Unwrap()",
                Writable: payload.Owned && !payload.Shared);
        }
    }
}
