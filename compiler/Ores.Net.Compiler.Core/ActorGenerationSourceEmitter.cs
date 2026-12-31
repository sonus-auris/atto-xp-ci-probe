using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Ores.Net.Runtime;
using Ores.Net.Runtime.Deploy;

namespace Ores.Net.Compiler;

/// <summary>
/// Build-time C# for one version of a source actor, for in-place hot upgrade
/// between versions linked into the same program (atto-spec ch. 24, sealed
/// mode: only prelinked choices). Nothing is compiled or loaded at run time,
/// so the output works under NativeAOT and with the JIT disabled.
///
/// <para>It takes the same checked IR as <see cref="ActorIncrementSourceEmitter"/>
/// in its zero-argument form. Hosted dispatch carries no payload yet, so typed
/// mail is refused. An actor of the scalar profile
/// (<see cref="VerifiedScalarActor"/>) takes int mail, and carries its
/// migration blocks as compiled code.</para>
/// </summary>
public static class ActorGenerationSourceEmitter
{
    /// <param name="method">The verified actor method.</param>
    /// <param name="label">
    /// Names this version's class, <c>Actor</c>_<c>label</c>, so several versions
    /// can be linked together. It is not part of the version's identity.
    /// </param>
    /// <param name="upgradeFrom">
    /// The version a live actor may be running. If its state cannot become this
    /// version's, nothing is emitted and the FormatException gives every reason.
    /// </param>
    public static string EmitCSharp(VerifiedActorIncrement method, string label,
        VerifiedActorIncrement? upgradeFrom = null)
    {
        ArgumentNullException.ThrowIfNull(method);
        if (upgradeFrom is not null && ActorUpgradeCheckV1.Refusals(upgradeFrom, method) is { Count: > 0 } refusals)
            throw new FormatException(string.Join('\n', refusals));
        if (!IsLabel(label))
            throw new ArgumentException("version label must be 1..32 ASCII letters, digits or '_'", nameof(label));
        if (method.ScalarMailParameter is not null)
            throw new NotSupportedException("typed actor mail has no hosted dispatch payload yet");
        var schema = method.Schema;
        if (method.Delta != 1 || method.FieldIndex < 0 || method.FieldIndex >= schema.Fields.Count ||
            schema.Fields[method.FieldIndex].Name != method.FieldName ||
            schema.Fields[method.FieldIndex].Kind != ActorStateFieldKind.Int64)
            throw new InvalidOperationException("Unverified actor increment IR");
        var layout = ActorStateLayoutPlan.FromSchema(schema).LayoutIdentity;

        var state = ActorUpgradeCheckV1.StateDescriptor(schema);
        var fields = new StringBuilder();
        foreach (var field in schema.Fields)
        {
            var isInt = field.Kind == ActorStateFieldKind.Int64;
            fields.Append("            new(OresVmHost.ActorStateScalarKind.");
            if (isInt)
                fields.Append("Int64, Int64Default: ").Append(field.Int64Default == long.MinValue
                    ? "long.MinValue" : Invariant(field.Int64Default) + "L");
            else
                fields.Append("Boolean, BooleanDefault: ").Append(field.BooleanDefault ? "true" : "false");
            fields.Append("),\n");
        }
        var protocol = $"atto.actor.protocol.v1|{schema.ActorName}|on_message()->int";
        var control = $"atto.actor.control.v1|parent=runtime-root|child={schema.ActorName}"
            + "|emits=ready,stopped,panic|accepts=init,stop|restart=new-incarnation";
        var defaults = string.Join(',', schema.Fields.Select(f => f.Kind == ActorStateFieldKind.Int64
            ? Invariant(f.Int64Default) : f.BooleanDefault ? "true" : "false"));
        // Everything that decides behaviour, so equal ids mean equal versions.
        var imageId = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n',
            "atto.net.actor.generation.v1", state, layout, protocol, control, defaults,
            $"add:{Invariant(method.FieldIndex)}:{Invariant(method.Delta)}"))));
        var names = string.Join(", ", schema.Fields.Select(f => '"' + f.Name + '"'));

        return $$"""
            // Generated from verified isolated actor IR; no runtime code generation.
            using Ores.Net.Runtime;
            using Ores.Net.Runtime.Deploy;
            namespace Atto.Generated;
            public static class {{schema.ActorName}}_{{label}}
            {
                public static readonly ActorCodeGenerationV1 Generation = new(
                    ImageId: "{{imageId}}",
                    StateDescriptor: "{{state}}",
                    LayoutIdentity: "{{layout}}",
                    ProtocolCanonical: "{{protocol}}",
                    ControlCanonical: "{{control}}",
                    Dispatch: Dispatch,
                    Fields: new OresVmHost.ActorStateField[]
                    {
            {{fields.ToString().TrimEnd('\n')}}
                    },
                    ConstantInitialized: new System.Collections.Generic.HashSet<string> { {{names}} });
                private static long Dispatch(OresVmHost.ActorDispatchScope scope)
                {
                    return scope.AddInt64({{Invariant(method.FieldIndex)}}, {{Invariant(method.Delta)}}L);
                }
            }

            """.Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    /// <summary>As above, for an actor of the scalar profile.</summary>
    public static string EmitCSharp(VerifiedScalarActor actor, string label, VerifiedScalarActor? upgradeFrom = null)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (upgradeFrom is not null && ActorUpgradeCheckV1.Refusals(upgradeFrom, actor) is { Count: > 0 } refusals)
            throw new FormatException(string.Join('\n', refusals));
        if (!IsLabel(label))
            throw new ArgumentException("version label must be 1..32 ASCII letters, digits or '_'", nameof(label));
        if (actor.Reply is null)
            throw new NotSupportedException("hosted dispatch returns the reply, so receive must end with self.send(...)");

        var name = actor.ActorName;
        var count = actor.Fields.Count;
        var state = ActorUpgradeCheckV1.StateDescriptor(actor);
        var layout = $"{name}|{Invariant(count)}:{new string('I', count)}";
        var protocol = $"atto.actor.protocol.v1|{name}|on_message(int)->void";
        var control = $"atto.actor.control.v1|parent=runtime-root|child={name}"
            + "|emits=ready,stopped,panic|accepts=init,stop|restart=new-incarnation";
        static string Names(IEnumerable<string> names) => string.Join(", ", names.Select(n => '"' + n + '"'));

        // Locals hold the state until the reply exists, so a turn that fails stores nothing.
        var code = new StringBuilder("    private static long Dispatch(OresVmHost.ActorDispatchScope scope)\n    {\n")
            .Append("        long mail = scope.Mail;\n");
        for (var i = 0; i < count; i++) code.Append($"        long f{Invariant(i)} = scope.ReadInt64({Invariant(i)});\n");
        foreach (var (field, value) in actor.Receive) code.Append($"        f{Invariant(field)} = {value.Emit()};\n");
        code.Append($"        long reply = {actor.Reply.Emit()};\n");
        foreach (var field in actor.Receive.Select(write => write.Field).Distinct().Order())
            code.Append($"        scope.WriteInt64({Invariant(field)}, f{Invariant(field)});\n");
        code.Append("        return reply;\n    }\n");

        IReadOnlyList<string> own = actor.Fields.Select(field => field.Name).ToArray();
        string Blocks(bool reverse)
        {
            var list = new StringBuilder();
            foreach (var (block, index) in actor.Blocks.Select((block, i) => (block, i)).Where(b => b.block.Reverse == reverse))
            {
                var (from, to) = reverse ? (own, block.Header) : (block.Header, own);
                list.Append($"            new(new[] {{ {Names(from)} }}, new[] {{ {Names(to)} }}, Migrate{Invariant(index)}),\n");
                code.Append($"    private static void Migrate{Invariant(index)}(System.ReadOnlySpan<long> from, System.Span<long> to)\n    {{\n");
                for (var i = 0; i < from.Count; i++) code.Append($"        long f{Invariant(i)} = from[{Invariant(i)}];\n");
                for (var i = 0; i < to.Count; i++) code.Append($"        to[{Invariant(i)}] = {block.Values[i].Emit()};\n");
                code.Append("    }\n");
            }
            return list.Length == 0 ? "null" : "new ActorStateBlockV1[]\n        {\n" + list + "        }";
        }
        var upgrades = Blocks(reverse: false);
        var downgrades = Blocks(reverse: true);
        var literals = actor.Fields.Where(field => actor.Literals.Contains(field.Name)).ToArray();
        // Everything that decides behaviour, so equal ids mean equal versions.
        var imageId = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n',
            "atto.net.actor.scalar.v1", state, layout, protocol, control, string.Join(',', actor.Initial.Select(Invariant)),
            Names(literals.Select(field => field.Name)), upgrades, downgrades, code.ToString()))));
        var fields = string.Concat(actor.Initial.Select(word =>
            $"            new(OresVmHost.ActorStateScalarKind.Int64, Int64Default: {(word == long.MinValue ? "long.MinValue" : Invariant(word) + "L")}),\n"));
        return $$"""
            // Generated from a verified .atto actor; no runtime code generation.
            #pragma warning disable CS1718 // comparing a field with itself is legal AttoLang
            using Ores.Net.Runtime;
            using Ores.Net.Runtime.Deploy;
            using Int64 = Ores.Net.Runtime.StrictSigned64Arithmetic;
            namespace Atto.Generated;
            public static class {{name}}_{{label}}
            {
                public static readonly ActorCodeGenerationV1 Generation = new(
                    ImageId: "{{imageId}}",
                    StateDescriptor: "{{state}}",
                    LayoutIdentity: "{{layout}}",
                    ProtocolCanonical: "{{protocol}}",
                    ControlCanonical: "{{control}}",
                    Dispatch: Dispatch,
                    Fields: new OresVmHost.ActorStateField[]
                    {
            {{fields.TrimEnd('\n')}}
                    },
                    ConstantInitialized: new System.Collections.Generic.HashSet<string> { {{Names(literals.Select(field => field.Name))}} },
                    UpgradesFrom: {{upgrades}},
                    DowngradesTo: {{downgrades}});
            {{code.ToString().TrimEnd('\n')}}
            }

            """.Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    private static bool IsLabel(string label) => label is { Length: >= 1 and <= 32 } &&
        label.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    private static string Invariant(long value) => value.ToString(CultureInfo.InvariantCulture);
}
