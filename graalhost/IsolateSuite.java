import dev.atto.tenancy.GuestTrust;
import dev.atto.tenancy.TenantGuest;
import dev.atto.tenancy.TenantVmHost;
import dev.atto.tenancy.TenantVmStatus;
import java.nio.file.Path;
import java.time.Duration;
import java.util.ArrayList;
import java.util.List;
import java.util.concurrent.atomic.AtomicInteger;
import org.graalvm.nativeimage.CurrentIsolate;
import org.graalvm.nativeimage.IsolateThread;
import org.graalvm.nativeimage.Isolates;
import org.graalvm.nativeimage.Isolates.CreateIsolateParameters;
import org.graalvm.nativeimage.c.function.CEntryPoint;
import org.graalvm.nativeimage.c.type.CCharPointer;
import org.graalvm.nativeimage.c.type.CTypeConversion;

/** Runs the hostile suite in several Graal isolates of one process at once, all on the same tenant-VM core. */
public final class IsolateSuite {
    private static int entered; // every isolate has its own copy

    @CEntryPoint
    private static int runIn(@CEntryPoint.IsolateThreadContext IsolateThread thread, CCharPointer core, CCharPointer guest,
            CCharPointer digest, CCharPointer cases) {
        try {
            if (++entered != 1) throw new IllegalStateException("isolates share statics");
            return HostileSuite.runAll(new String[] {CTypeConversion.toJavaString(core), CTypeConversion.toJavaString(guest),
                    CTypeConversion.toJavaString(digest), CTypeConversion.toJavaString(cases)});
        } catch (Throwable thrown) {
            thrown.printStackTrace();
            return 3;
        }
    }

    private static TenantVmHost left; // so that the garbage collector does not close it

    /** Leaves everything open after an asynchronous turn. That must not keep the isolate from being torn down. */
    @CEntryPoint
    private static int leaveOpen(@CEntryPoint.IsolateThreadContext IsolateThread thread, CCharPointer core, CCharPointer guest,
            CCharPointer digest) {
        try {
            left = new TenantVmHost(Path.of(CTypeConversion.toJavaString(core)), 1, 1);
            TenantGuest library = left.loadGuest(Path.of(CTypeConversion.toJavaString(guest)), CTypeConversion.toJavaString(digest), GuestTrust.REVIEWED);
            return left.open("left", library, Duration.ofSeconds(5)).spawn(0).callAsync(new byte[24]).join().status() == TenantVmStatus.OK ? 0 : 1;
        } catch (Throwable thrown) {
            thrown.printStackTrace();
            return 3;
        }
    }

    private static void tearDownWithOpenHost(String[] args, AtomicInteger bad) throws InterruptedException {
        Thread thread = new Thread(() -> {
            IsolateThread isolate = Isolates.createIsolate(new CreateIsolateParameters.Builder().build());
            try (var core = CTypeConversion.toCString(args[1]); var guest = CTypeConversion.toCString(args[2]);
                    var digest = CTypeConversion.toCString(args[3])) {
                if (leaveOpen(isolate, core.get(), guest.get(), digest.get()) != 0) bad.incrementAndGet();
            }
            Isolates.tearDownIsolate(isolate);
        });
        thread.setDaemon(true); // or a hang would keep this process from reporting it
        thread.start();
        boolean done = thread.join(Duration.ofSeconds(30));
        System.out.println("isolate with an open host: " + (done ? "torn down" : "HANGS"));
        if (!done) bad.incrementAndGet();
    }

    public static void main(String[] args) throws Exception {
        int count = Integer.parseInt(args[0]);
        AtomicInteger bad = new AtomicInteger();
        List<Thread> threads = new ArrayList<>();
        for (int i = 0; i < count; ++i) {
            int number = i;
            Thread thread = new Thread(() -> {
                IsolateThread isolate = Isolates.createIsolate(new CreateIsolateParameters.Builder().build());
                try (var core = CTypeConversion.toCString(args[1]); var guest = CTypeConversion.toCString(args[2]);
                        var digest = CTypeConversion.toCString(args[3]); var cases = CTypeConversion.toCString(args[4])) {
                    int result = runIn(isolate, core.get(), guest.get(), digest.get(), cases.get());
                    System.out.println("isolate " + number + " suite " + result);
                    if (result != 0) bad.incrementAndGet();
                }
                long start = System.nanoTime();
                Isolates.tearDownIsolate(isolate);
                System.out.println("isolate " + number + " torn down in " + (System.nanoTime() - start) / 1_000_000 + " ms");
            });
            threads.add(thread);
            thread.start();
        }
        for (Thread thread : threads) thread.join();
        tearDownWithOpenHost(args, bad);
        // The first isolate still works after the others are gone.
        if (HostileSuite.runAll(new String[] {args[1], args[2], args[3], args[4]}) != 0) bad.incrementAndGet();
        System.out.println(bad.get() == 0 ? "ISOLATE_SUITE_PASS: " + count + " isolates" : "ISOLATE_SUITE_FAIL: " + bad);
        System.exit(bad.get() == 0 ? 0 : 1);
    }
}
