// The shared hostile tenant suite, run from a .NET process on the shared tenant-VM core.
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

const uint RequiredApiVersion = 1;
if (args.Length != 3) { Console.Error.WriteLine("usage: GUEST_LIBRARY SHA256 CASES_TSV"); return 2; }
if (Core.ApiVersion() < RequiredApiVersion) { Console.Error.WriteLine("libtenantvm is too old"); return 2; }

var suite = new Suite();
return suite.Run(args[0], args[1], args[2]);

internal sealed record Case(string Name, long Op, string A, string B, uint DeadlineMs, string[] Status, string[] Reason, string Reply);

internal sealed class Suite
{
    private const int Rounds = 5;
    private IntPtr _host, _guest, _neighbour;
    private long _neighbourState = 0x5ec4e7, _peer;
    private int _failures, _nullFaults, _collections;
    private volatile bool _stop;
    private string? _alwaysNull = null;

    private bool Fail(string message)
    {
        Console.Error.WriteLine("  FAIL " + message);
        Interlocked.Increment(ref _failures);
        return false;
    }

    private long Number(string text)
    {
        if (text == "@peer") return _peer;
        return text.StartsWith("0x", StringComparison.Ordinal)
            ? unchecked((long)ulong.Parse(text.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture))
            : long.Parse(text, CultureInfo.InvariantCulture);
    }

    private unsafe int Turn(IntPtr actor, long op, long a, long b, out long reply)
    {
        long* input = stackalloc long[3] { op, a, b };
        long output = 0;
        int status = Core.Call(_host, actor, (byte*)input, 24, (byte*)&output, 8, out uint length);
        reply = output;
        return status == 0 && length != 8 ? -1 : status;
    }

    private void NeighbourUnharmed(string after)
    {
        int status = Turn(_neighbour, 0, 1, 0, out long reply);
        ++_neighbourState;
        if (status != 0 || reply != _neighbourState)
            Fail($"{after}: the neighbour got {Core.StatusName(status)}, state {reply}, want {_neighbourState}");
    }

    private bool RunCase(Case c, string tenant)
    {
        IntPtr vm = Core.OpenGuest(_host, tenant, _guest, c.DeadlineMs, out int status);
        if (vm == IntPtr.Zero) return Fail($"{c.Name}: open: {Core.StatusName(status)}");
        IntPtr actor = Core.Spawn(_host, vm, 0, out status);
        if (actor == IntPtr.Zero) return Fail($"{c.Name}: spawn: {Core.StatusName(status)}");
        status = Turn(actor, c.Op, Number(c.A), Number(c.B), out long reply);
        bool ok = true;
        if (!c.Status.Contains(Core.StatusName(status)))
            ok = Fail($"{c.Name}: status {Core.StatusName(status)}, want {string.Join('|', c.Status)}");
        if (c.Reply == "nonzero") { if (reply == 0) ok = Fail($"{c.Name}: reply 0"); }
        else if (c.Reply is not ("*" or "-") && reply != Number(c.Reply)) ok = Fail($"{c.Name}: reply {reply}, want {c.Reply}");
        if (c.Reason is ["-"])
        {
            if ((status = Turn(actor, 0, 0, 0, out _)) != 0)
                ok = Fail($"{c.Name}: the tenant should live on, got {Core.StatusName(status)}");
            Core.Kill(_host, vm);
            Core.WaitClosed(_host, vm);
        }
        else
        {
            if (status == 0) Core.Kill(_host, vm); // already a failure; do not wait forever
            string reason = Core.ReasonName(Core.WaitClosed(_host, vm));
            if (!c.Reason.Contains(reason)) ok = Fail($"{c.Name}: ended by {reason}, want {string.Join('|', c.Reason)}");
        }
        Core.ActorFree(actor);
        Core.VmFree(vm);
        return ok;
    }

    private static Case[] ReadCases(string path) => File.ReadLines(path)
        .Where(line => line.Length != 0 && line[0] != '#')
        .Select(line => line.Split('\t'))
        .Select(c => c.Length == 8
            ? new Case(c[0], long.Parse(c[1], CultureInfo.InvariantCulture), c[2], c[3],
                uint.Parse(c[4], CultureInfo.InvariantCulture), c[5].Split('|'), c[6].Split('|'), c[7])
            : throw new InvalidDataException("bad case: " + string.Join('\t', c)))
        .ToArray();

    // What a busy CLR does beside the guests: collect garbage, and use SIGSEGV for managed null checks.
    private void CollectGarbage()
    {
        var keep = new List<byte[]>();
        while (!_stop)
        {
            keep.Add(new byte[4096]);
            if (keep.Count <= 2000) continue;
            keep.Clear();
            GC.Collect();
            ++_collections;
        }
    }
    private void TakeNullFaults()
    {
        while (!_stop)
        {
            try { _ = _alwaysNull!.Length; Fail("a null dereference did not throw"); return; }
            catch (NullReferenceException) { ++_nullFaults; }
        }
    }

    public int Run(string guestPath, string digest, string casesPath)
    {
        if (Core.GuestLoad(guestPath, new string('0', 64)) != IntPtr.Zero) Fail("a wrong digest was accepted");
        _guest = Core.GuestLoad(guestPath, digest);
        _host = Core.HostNew(8, 1000);
        if (_guest == IntPtr.Zero || _host == IntPtr.Zero) { Console.Error.WriteLine("no guest or no host"); return 2; }
        IntPtr vm = Core.OpenGuest(_host, "neighbour", _guest, 2000, out int status);
        _neighbour = Core.Spawn(_host, vm, 0, out status);
        if (_neighbour == IntPtr.Zero) { Console.Error.WriteLine("neighbour: " + Core.StatusName(status)); return 2; }
        if (Turn(_neighbour, 0, _neighbourState, 0, out long reply) != 0 || reply != _neighbourState) Fail("neighbour's first turn");
        if (Turn(_neighbour, 9, 0, 0, out _peer) != 0 || _peer == 0) Fail("neighbour's spawn");

        Case[] cases = ReadCases(casesPath);
        if (cases.Length == 0) { Console.Error.WriteLine("no cases"); return 2; }
        var noise = new[] { new Thread(CollectGarbage), new Thread(TakeNullFaults) };
        foreach (Thread t in noise) t.Start();

        foreach (Case c in cases)
        {
            bool ok = RunCase(c, "attacker");
            Console.WriteLine($"  {c.Name,-28} {(ok ? "ok" : "FAILED")}");
            NeighbourUnharmed(c.Name);
        }

        int running = cases.Length, turns = 0;
        Thread[] attackers = cases.Select(c => new Thread(() =>
        {
            for (int round = 0; round < Rounds; ++round) RunCase(c, $"{c.Name}.{round}");
            Interlocked.Decrement(ref running);
        })).ToArray();
        foreach (Thread t in attackers) t.Start();
        for (; Volatile.Read(ref running) != 0; ++turns) NeighbourUnharmed("all at once");
        foreach (Thread t in attackers) t.Join();
        Console.WriteLine($"  {cases.Length} attackers at once, {Rounds} rounds: the neighbour did {turns} correct turns meanwhile");

        if ((status = Large()) != 10) Fail("large payload: " + Core.StatusName(status));
        if (Core.Spawn(_host, vm, 1, out status) != IntPtr.Zero || Core.StatusName(status) != "BadKind") Fail("bad kind: " + Core.StatusName(status));
        if (Core.OpenGuest(_host, "neighbour", _guest, 2000, out status) != IntPtr.Zero || Core.StatusName(status) != "DuplicateTenant")
            Fail("duplicate tenant: " + Core.StatusName(status));

        IntPtr spinning = Core.OpenGuest(_host, "spinning", _guest, 60000, out status);
        IntPtr spinner = Core.Spawn(_host, spinning, 0, out status);
        if (spinner == IntPtr.Zero) { Console.Error.WriteLine("spinning: " + Core.StatusName(status)); return 2; }
        var caller = new Thread(() =>
        {
            int ended = Turn(spinner, 6, 0, 0, out _);
            if (Core.StatusName(ended) != "TenantFailed") Fail("killed turn returned " + Core.StatusName(ended));
        });
        caller.Start();
        Thread.Sleep(50);
        Core.Kill(_host, spinning);
        string reason = Core.ReasonName(Core.WaitClosed(_host, spinning));
        if (reason != "HostKill") Fail("kill: " + reason);
        caller.Join();
        NeighbourUnharmed("kill");

        _stop = true;
        foreach (Thread t in noise) t.Join();
        if (_nullFaults == 0 || _collections == 0) Fail("the CLR was idle, so this run shows nothing about sharing signals");
        Core.ActorFree(spinner);
        Core.VmFree(spinning);
        Core.ActorFree(_neighbour);
        Core.VmFree(vm);
        Core.HostFree(_host);
        Core.GuestFree(_guest);
        string runtime = RuntimeFeature.IsDynamicCodeSupported ? "CoreCLR JIT" : "NativeAOT";
        Console.WriteLine($"  {runtime}: {_collections} forced collections and {_nullFaults} managed null faults meanwhile");
        Console.WriteLine(_failures == 0 ? $"HOSTILE_SUITE_PASS: {cases.Length} cases" : $"HOSTILE_SUITE_FAIL: {_failures}");
        return _failures == 0 ? 0 : 1;
    }

    private unsafe int Large()
    {
        var payload = new byte[1 << 20];
        fixed (byte* input = payload) return Core.Call(_host, _neighbour, input, (uint)payload.Length, null, 0, out _);
    }
}

// TenantVmCApi.h, version 1. Calls that block are not marked SuppressGCTransition, so the GC never waits for them.
internal static unsafe class Core
{
    private const string Library = "tenantvm";

    static Core() => NativeLibrary.SetDllImportResolver(typeof(Core).Assembly, (name, _, _) =>
        name == Library && Environment.GetEnvironmentVariable("TENANT_VM_LIBRARY") is { Length: > 0 } path
            ? NativeLibrary.Load(path) : IntPtr.Zero);

    [DllImport(Library, EntryPoint = "ores_vm_c_api_version")] public static extern uint ApiVersion();
    [DllImport(Library, EntryPoint = "ores_vm_c_host_new")] public static extern IntPtr HostNew(uint carriers, uint maxVms);
    [DllImport(Library, EntryPoint = "ores_vm_c_host_free")] public static extern void HostFree(IntPtr host);
    [DllImport(Library, EntryPoint = "ores_vm_c_guest_load")] public static extern IntPtr GuestLoad([MarshalAs(UnmanagedType.LPUTF8Str)] string path, [MarshalAs(UnmanagedType.LPUTF8Str)] string sha256);
    [DllImport(Library, EntryPoint = "ores_vm_c_guest_free")] public static extern void GuestFree(IntPtr guest);
    [DllImport(Library, EntryPoint = "ores_vm_c_open_guest")] public static extern IntPtr OpenGuest(IntPtr host, [MarshalAs(UnmanagedType.LPUTF8Str)] string tenant, IntPtr guest, uint deadlineMs, out int status);
    [DllImport(Library, EntryPoint = "ores_vm_c_vm_free")] public static extern void VmFree(IntPtr vm);
    [DllImport(Library, EntryPoint = "ores_vm_c_spawn")] public static extern IntPtr Spawn(IntPtr host, IntPtr vm, uint kind, out int status);
    [DllImport(Library, EntryPoint = "ores_vm_c_actor_free")] public static extern void ActorFree(IntPtr actor);
    [DllImport(Library, EntryPoint = "ores_vm_c_call")] public static extern int Call(IntPtr host, IntPtr actor, byte* input, uint inputLength, byte* output, uint outputCapacity, out uint outputLength);
    [DllImport(Library, EntryPoint = "ores_vm_c_kill")] public static extern int Kill(IntPtr host, IntPtr vm);
    [DllImport(Library, EntryPoint = "ores_vm_c_wait_closed")] public static extern int WaitClosed(IntPtr host, IntPtr vm);
    [DllImport(Library, EntryPoint = "ores_vm_c_status_name")] private static extern IntPtr StatusNameRaw(int status);
    [DllImport(Library, EntryPoint = "ores_vm_c_reason_name")] private static extern IntPtr ReasonNameRaw(int reason);
    public static string StatusName(int status) => Marshal.PtrToStringUTF8(StatusNameRaw(status))!;
    public static string ReasonName(int reason) => Marshal.PtrToStringUTF8(ReasonNameRaw(reason))!;
}
