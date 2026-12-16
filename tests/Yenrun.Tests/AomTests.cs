using System.Text;
using Wasmtime;
using Yenrun.Core;
using Xunit;

namespace Yenrun.Tests;

public sealed class AomTests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "fixtures", name);

    private static AomSession OpenSession(string fixture, long fuel = 200_000_000, int maxObjects = 100_000) =>
        new(File.ReadAllBytes(Fixture(fixture)), fuel, 64, maxObjects, new StringWriter(), new StringWriter());

    [Fact]
    public void ReferenceCountingDestroysAcyclicGraphAndReusesStorage()
    {
        var heap = new AomHeap(1_000);
        var roots = heap.CreateRootSet();
        var a = heap.CreateObject();
        var b = heap.CreateObject();
        heap.SetField(a, 0, b);
        heap.Release(b);
        roots.Add(a);

        var stats = heap.Stats;
        Assert.Equal(2, stats.LiveObjects);
        Assert.Equal(0, stats.TotalDestroyed);

        Assert.True(roots.Remove(a));
        stats = heap.Stats;
        Assert.Equal(0, stats.LiveObjects);
        Assert.Equal(2, stats.SlotsAllocated);
        Assert.Equal(2, stats.FreeSlots);
        Assert.Equal(2, stats.TotalDestroyed);

        for (var i = 0; i < 100; i++)
        {
            var handle = heap.CreateObject();
            heap.Release(handle);
        }

        stats = heap.Stats;
        Assert.Equal(0, stats.LiveObjects);
        Assert.Equal(2, stats.SlotsAllocated);
        Assert.True(stats.SlotsReused >= 100);
        Assert.True(stats.TotalAllocated >= 102);
        Assert.True(stats.TotalDestroyed >= 102);
    }

    [Fact]
    public void StrongCyclesAreRejectedAndWeakCyclesDoNotKeepTargetsAlive()
    {
        var heap = new AomHeap(1_000);
        var roots = heap.CreateRootSet();
        var a = heap.CreateObject();
        var b = heap.CreateObject();
        heap.SetField(a, 0, b);
        heap.Release(b);

        Assert.Throws<TrapException>(() => heap.SetField(b, 0, a));
        heap.SetWeakField(b, 0, a);
        roots.Add(a);

        var weak = heap.GetWeakField(b, 0);
        Assert.Equal(a, weak);
        heap.Release(weak);

        roots.Remove(a);
        Assert.Equal(0, heap.Stats.LiveObjects);
        Assert.Equal(2, heap.Stats.TotalDestroyed);

        var owner = heap.CreateObject();
        var target = heap.CreateObject();
        heap.SetWeakField(owner, 0, target);
        heap.Release(target);
        Assert.Equal(0, heap.GetWeakField(owner, 0));
        heap.Release(owner);
        Assert.Equal(0, heap.Stats.LiveObjects);
    }

    [Fact]
    public void SharedReferencesNestedArraysAndStringsSurviveUntilLastReference()
    {
        var heap = new AomHeap(1_000);
        var firstRoots = heap.CreateRootSet();
        var secondRoots = heap.CreateRootSet();
        var root = heap.CreateObject();
        var array = heap.CreateArray();
        var child = heap.CreateObject();
        var text = heap.CreateString(Encoding.UTF8.GetBytes("hello"));

        heap.SetField(root, 0, array);
        heap.SetField(root, 1, child);
        heap.ArrayPush(array, child);
        heap.ArrayPush(array, text);
        heap.ArrayPush(array, child);

        heap.Release(array);
        heap.Release(child);
        heap.Release(text);
        firstRoots.Add(root);
        var extra = heap.Retain(root);
        secondRoots.Add(extra);

        Assert.Equal(4, heap.Stats.LiveObjects);
        Assert.Equal(0, heap.Kind(root));
        Assert.Equal(1, heap.Kind(array));
        Assert.Equal(2, heap.Kind(text));
        Assert.Equal(3, heap.ArrayLength(array));
        Assert.Equal(5, heap.StringLength(text));
        Assert.Equal((int)'h', heap.StringByte(text, 0));
        Assert.Equal((int)'o', heap.StringByte(text, 4));

        var first = heap.ArrayGet(array, 0);
        var second = heap.ArrayGet(array, 1);
        var third = heap.ArrayGet(array, 2);
        Assert.Equal(child, first);
        Assert.Equal(text, second);
        Assert.Equal(child, third);
        heap.Release(first);
        heap.Release(second);
        heap.Release(third);

        firstRoots.Remove(root);
        Assert.Equal(4, heap.Stats.LiveObjects);

        secondRoots.Remove(root);
        Assert.Equal(0, heap.Stats.LiveObjects);
        Assert.Equal(4, heap.Stats.TotalDestroyed);
    }

    [Fact]
    public void InvalidHandlesKindsAndBoundsTrap()
    {
        var heap = new AomHeap(100);
        var roots = heap.CreateRootSet();
        var obj = heap.CreateObject();
        var array = heap.CreateArray();
        var text = heap.CreateString(Encoding.UTF8.GetBytes("hi"));

        Assert.Throws<TrapException>(() => heap.GetField(0, 0));
        Assert.Throws<TrapException>(() => heap.GetField(obj, -1));
        Assert.Throws<TrapException>(() => heap.Kind(0));
        Assert.Throws<TrapException>(() => heap.ArrayPush(obj, obj));
        Assert.Throws<TrapException>(() => heap.ArrayGet(array, 0));
        Assert.Throws<TrapException>(() => heap.ArraySet(array, 0, obj));
        Assert.Throws<TrapException>(() => heap.StringByte(text, 2));
        Assert.Throws<TrapException>(() => heap.StringByte(text, -1));
        Assert.Throws<TrapException>(() => roots.Add(0));

        heap.Release(obj);
        heap.Release(array);
        heap.Release(text);
        Assert.Throws<TrapException>(() => heap.GetField(obj, 0));
        Assert.Throws<TrapException>(() => heap.Release(obj));
    }

    [Fact]
    public void EventAndCoroutineRootSetsAreIndependent()
    {
        var heap = new AomHeap(1_000);
        var eventRoots = heap.CreateRootSet();
        var coroutineRoots = heap.CreateRootSet();
        var shared = heap.CreateObject();
        var eventOnly = heap.CreateObject();
        var coroutineOnly = heap.CreateObject();

        eventRoots.Add(shared);
        var sharedExtra = heap.Retain(shared);
        coroutineRoots.Add(sharedExtra);
        eventRoots.Add(eventOnly);
        coroutineRoots.Add(coroutineOnly);

        Assert.Equal(3, heap.Stats.LiveObjects);

        eventRoots.Clear();
        Assert.Equal(2, heap.Stats.LiveObjects);

        coroutineRoots.Clear();
        Assert.Equal(0, heap.Stats.LiveObjects);
    }

    [Fact]
    public void WasmAbiSupportsObjectsArraysStringsAndWeakCycles()
    {
        using var session = OpenSession("aom-api.wasm");
        var heap = session.Heap;
        var roots = heap.CreateRootSet();
        var root = session.InvokeHandle("new_object", []);
        var obj = session.InvokeHandle("new_object", []);
        var friend = session.InvokeHandle("new_object", []);
        var array = session.InvokeHandle("new_array", []);
        var text = session.InvokeHandle("new_string_hello", []);

        roots.Add(root);
        roots.Add(obj);
        roots.Add(friend);
        roots.Add(array);
        roots.Add(text);

        session.InvokeVoid("set_field", [obj, 0, friend]);
        session.InvokeVoid("set_weak_field", [friend, 0, obj]);
        session.InvokeVoid("set_field", [root, 0, array]);
        session.InvokeVoid("set_field", [root, 1, obj]);
        session.InvokeVoid("set_field", [root, 2, text]);
        session.InvokeVoid("array_push", [array, obj]);
        session.InvokeVoid("array_push", [array, friend]);
        session.InvokeVoid("array_set", [array, 1, obj]);

        Assert.Equal(0, session.Invoke("kind", [root]));
        Assert.Equal(1, session.Invoke("kind", [array]));
        Assert.Equal(2, session.Invoke("kind", [text]));
        Assert.Equal(2, session.Invoke("array_length", [array]));
        Assert.Equal(5, session.Invoke("string_length", [text]));
        Assert.Equal((int)'e', session.Invoke("string_byte", [text, 1]));

        var got = session.InvokeHandle("get_field", [obj, 0]);
        Assert.Equal(friend, got);
        heap.Release(got);

        var first = session.InvokeHandle("array_get", [array, 0]);
        var second = session.InvokeHandle("array_get", [array, 1]);
        Assert.Equal(obj, first);
        Assert.Equal(obj, second);
        heap.Release(first);
        heap.Release(second);

        roots.Clear();
        Assert.Equal(0, heap.Stats.LiveObjects);
    }

    [Fact]
    public void SparseFieldsAndReusedSlotsDoNotExposeStaleValues()
    {
        var heap = new AomHeap(1_000);
        var roots = heap.CreateRootSet();
        var owner = heap.CreateObject();
        var child = heap.CreateObject();
        heap.SetField(owner, 3, child);
        heap.SetWeakField(owner, 2, child);
        heap.Release(child);
        roots.Add(owner);

        Assert.Equal(0, heap.GetField(owner, 0));
        var strong = heap.GetField(owner, 3);
        Assert.Equal(child, strong);
        heap.Release(strong);
        Assert.Equal(0, heap.GetWeakField(owner, 1));
        var weak = heap.GetWeakField(owner, 2);
        Assert.Equal(child, weak);
        heap.Release(weak);

        roots.Remove(owner);
        Assert.Equal(0, heap.Stats.LiveObjects);

        var fresh = heap.CreateObject();
        Assert.Equal(0, heap.GetField(fresh, 0));
        Assert.Equal(0, heap.GetWeakField(fresh, 0));
        var freshChild = heap.CreateObject();
        heap.SetField(fresh, 2, freshChild);
        heap.Release(freshChild);
        Assert.Equal(0, heap.GetField(fresh, 0));
        Assert.Equal(0, heap.GetField(fresh, 1));
        var got = heap.GetField(fresh, 2);
        Assert.Equal(freshChild, got);
        heap.Release(got);
        heap.Release(fresh);
        Assert.Equal(0, heap.Stats.LiveObjects);
    }

    [Fact]
    public void ModuleTemporaryHandlesAreDestroyedWhenTheCallReturns()
    {
        using var session = OpenSession("aom-api.wasm");

        Assert.Equal(0, session.Invoke("discard", []));

        var stats = session.Heap.Stats;
        Assert.Equal(0, stats.LiveObjects);
        Assert.Equal(1, stats.TotalAllocated);
        Assert.Equal(1, stats.TotalDestroyed);
        Assert.Equal(1, stats.FreeSlots);
    }

    [Fact]
    public void CompositeChildAbiCreatesAttachedObjectsWithoutLeaking()
    {
        using var session = OpenSession("aom-api.wasm");
        var heap = session.Heap;
        var roots = heap.CreateRootSet();
        var root = session.InvokeHandle("new_object", []);
        roots.Add(root);

        for (var i = 0; i < 5_000; i++)
        {
            var result = session.InvokeHandle("step_child", [root]);
            heap.Release(result);
        }

        var stats = heap.Stats;
        Assert.Equal(3, stats.LiveObjects);
        Assert.True(stats.SlotsAllocated < 50);
        Assert.True(stats.SlotsReused > 5_000);
        roots.Remove(root);
        Assert.Equal(0, heap.Stats.LiveObjects);
    }

    [Fact]
    public void NewChildWithWeakCreatesWeakBackReferenceAndPreparedExportsWork()
    {
        using var session = OpenSession("aom-api.wasm");
        var heap = session.Heap;
        var roots = heap.CreateRootSet();
        var root = session.InvokeHandle("new_object", []);
        roots.Add(root);
        var step = session.PrepareHandleExport1("step_child");

        var first = step(root);
        heap.Release(first);
        var firstFromRoot = session.InvokeHandle("get_field", [root, 0]);
        var second = session.InvokeHandle("get_field", [firstFromRoot, 0]);
        var weak = session.InvokeHandle("get_weak_field", [second, 0]);
        Assert.Equal(firstFromRoot, weak);
        heap.Release(weak);
        heap.Release(second);
        heap.Release(firstFromRoot);

        var create = session.PrepareHandleExport0("new_object");
        var extra = create();
        Assert.Equal(0, session.Invoke("kind", [extra]));
        heap.Release(extra);

        roots.Remove(root);
        Assert.Equal(0, heap.Stats.LiveObjects);
    }

    [Fact]
    public void WasmBatchAbiCreatesGraphAndForwardsResultHandles()
    {
        using var session = OpenSession("aom-api.wasm");
        var heap = session.Heap;
        var roots = heap.CreateRootSet();
        var root = session.InvokeHandle("new_object", []);
        roots.Add(root);
        var step = session.PrepareHandleExport1("step_batch");

        var first = step(root);
        heap.Release(first);
        var firstFromRoot = session.InvokeHandle("get_field", [root, 0]);
        var second = session.InvokeHandle("get_field", [firstFromRoot, 0]);
        var weak = session.InvokeHandle("get_weak_field", [second, 0]);
        Assert.Equal(firstFromRoot, weak);
        heap.Release(weak);
        heap.Release(second);
        heap.Release(firstFromRoot);

        for (var i = 0; i < 5_000; i++)
        {
            var result = step(root);
            heap.Release(result);
        }

        var stats = heap.Stats;
        Assert.Equal(3, stats.LiveObjects);
        Assert.True(stats.SlotsAllocated < 50);
        Assert.True(stats.SlotsReused > 5_000);
        roots.Remove(root);
        Assert.Equal(0, heap.Stats.LiveObjects);
    }

    [Fact]
    public void YenscriptProgramCanUseBatchAbiWithTableCommands()
    {
        using var session = OpenSession("aom-yenscript.wasm");
        var heap = session.Heap;
        var roots = heap.CreateRootSet();
        var root = session.InvokeHandle("makeCycle", []);
        roots.Add(root);

        var first = session.InvokeHandle("batchStep", [root]);
        heap.Release(first);
        Assert.Equal(3, heap.Stats.LiveObjects);

        roots.Remove(root);
        Assert.Equal(0, heap.Stats.LiveObjects);
    }

    [Fact]
    public void BatchAbiSupportsStringsAndResultForwarding()
    {
        using var session = OpenSession("aom-api.wasm");

        Assert.Equal(5, session.Invoke("batch_string_length", []));
        Assert.Equal(0, session.Heap.Stats.LiveObjects);
    }

    [Fact]
    public void LinkedChildAbiCreatesTwoLevelBackReferenceInOneCall()
    {
        using var session = OpenSession("aom-api.wasm");
        var heap = session.Heap;
        var roots = heap.CreateRootSet();
        var root = session.InvokeHandle("new_object", []);
        roots.Add(root);
        var step = session.PrepareHandleExport1("step_linked");

        var first = step(root);
        heap.Release(first);
        var firstFromRoot = session.InvokeHandle("get_field", [root, 0]);
        var second = session.InvokeHandle("get_field", [firstFromRoot, 0]);
        var weak = session.InvokeHandle("get_weak_field", [second, 0]);
        Assert.Equal(firstFromRoot, weak);
        heap.Release(weak);
        heap.Release(second);
        heap.Release(firstFromRoot);

        for (var i = 0; i < 5_000; i++)
        {
            var result = step(root);
            heap.Release(result);
        }

        var stats = heap.Stats;
        Assert.Equal(3, stats.LiveObjects);
        Assert.True(stats.SlotsAllocated < 50);
        Assert.True(stats.SlotsReused > 5_000);
        roots.Remove(root);
        Assert.Equal(0, heap.Stats.LiveObjects);
    }

    [Fact]
    public void BatchLoopRunsLinkedChildOperationsWithoutHandleGrowth()
    {
        using var session = OpenSession("aom-api.wasm");
        var heap = session.Heap;
        var roots = heap.CreateRootSet();
        var root = session.InvokeHandle("new_object", []);
        roots.Add(root);

        var run = session.PrepareVoidExport3("run_linked_batch");
        run(root, 10_000, 8);

        var stats = heap.Stats;
        Assert.Equal(3, stats.LiveObjects);
        Assert.Equal(4, stats.SlotsAllocated);
        Assert.True(stats.SlotsReused > 10_000);

        var first = session.InvokeHandle("get_field", [root, 0]);
        var second = session.InvokeHandle("get_field", [first, 0]);
        var weak = session.InvokeHandle("get_weak_field", [second, 0]);
        Assert.Equal(first, weak);
        heap.Release(weak);
        heap.Release(second);
        heap.Release(first);

        roots.Remove(root);
        Assert.Equal(0, heap.Stats.LiveObjects);
    }

    [Fact]
    public void BatchRepeatRunsPreparedLinkedChildTable()
    {
        using var session = OpenSession("aom-api.wasm");
        var heap = session.Heap;
        var roots = heap.CreateRootSet();
        var root = session.InvokeHandle("new_object", []);
        roots.Add(root);

        var run = session.PrepareVoidExport3("run_linked_batch_repeat");
        run(root, 10_000, 8);

        var stats = heap.Stats;
        Assert.Equal(3, stats.LiveObjects);
        Assert.Equal(4, stats.SlotsAllocated);
        Assert.True(stats.SlotsReused > 10_000);

        var first = session.InvokeHandle("get_field", [root, 0]);
        var second = session.InvokeHandle("get_field", [first, 0]);
        var weak = session.InvokeHandle("get_weak_field", [second, 0]);
        Assert.Equal(first, weak);
        heap.Release(weak);
        heap.Release(second);
        heap.Release(first);

        roots.Remove(root);
        Assert.Equal(0, heap.Stats.LiveObjects);
    }

    [Fact]
    public void WeakFieldsDoNotAliasReusedSlots()
    {
        var heap = new AomHeap(1_000);
        var owner = heap.CreateObject();
        var target = heap.CreateObject();
        heap.SetWeakField(owner, 0, target);
        heap.Release(target);

        var replacement = heap.CreateObject();
        Assert.Equal(0, heap.GetWeakField(owner, 0));

        heap.Release(replacement);
        heap.Release(owner);
        Assert.Equal(0, heap.Stats.LiveObjects);
    }

    [Fact]
    public void VoidLinkedChildAndInternalLoopDoNotAccumulateTemporaries()
    {
        using var session = OpenSession("aom-api.wasm");
        var heap = session.Heap;
        var roots = heap.CreateRootSet();
        var root = session.InvokeHandle("new_object", []);
        roots.Add(root);

        var step = session.PrepareVoidExport1("step_linked_void");

        for (var i = 0; i < 5_000; i++)
            step(root);

        var afterVoid = heap.Stats;
        Assert.Equal(3, afterVoid.LiveObjects);
        Assert.Equal(4, afterVoid.SlotsAllocated);
        Assert.True(afterVoid.SlotsReused > 5_000);

        var run = session.PrepareVoidExport2("run_linked_many");
        run(root, 10_000);

        var afterLoop = heap.Stats;
        Assert.Equal(3, afterLoop.LiveObjects);
        Assert.Equal(4, afterLoop.SlotsAllocated);
        Assert.True(afterLoop.SlotsReused > 15_000);

        var first = session.InvokeHandle("get_field", [root, 0]);
        var second = session.InvokeHandle("get_field", [first, 0]);
        var weak = session.InvokeHandle("get_weak_field", [second, 0]);
        Assert.Equal(first, weak);
        heap.Release(weak);
        heap.Release(second);
        heap.Release(first);
        Assert.Equal(3, heap.Stats.LiveObjects);

        roots.Remove(root);
        Assert.Equal(0, heap.Stats.LiveObjects);
    }

    [Fact]
    public void WasmStepLoopRunsLongWithoutLeakingCycles()
    {
        using var session = OpenSession("aom-api.wasm");
        var heap = session.Heap;
        var roots = heap.CreateRootSet();
        var root = session.InvokeHandle("new_object", []);
        roots.Add(root);

        for (var i = 0; i < 20_000; i++)
        {
            var result = session.InvokeHandle("step", [root]);
            heap.Release(result);

            if (i % 100 == 0)
            {
                var stats = heap.Stats;
                Assert.Equal(3, stats.LiveObjects);
                Assert.True(stats.SlotsAllocated < 50);
            }
        }

        var finalStats = heap.Stats;
        Assert.Equal(3, finalStats.LiveObjects);
        Assert.True(finalStats.SlotsAllocated < 50);
        Assert.True(finalStats.SlotsReused > 10_000);
        Assert.True(finalStats.TotalDestroyed > 10_000);
        Assert.True(finalStats.HeapBytes < 4_096);

        roots.Remove(root);
        Assert.Equal(0, heap.Stats.LiveObjects);
    }

    [Fact]
    public void DisposingSessionReleasesRootsAndBlocksCalls()
    {
        var session = OpenSession("aom-api.wasm");
        var roots = session.Heap.CreateRootSet();
        var root = session.InvokeHandle("new_object", []);
        roots.Add(root);
        Assert.Equal(1, session.Heap.Stats.LiveObjects);

        session.Dispose();

        Assert.Equal(0, session.Heap.Stats.LiveObjects);
        Assert.Throws<ObjectDisposedException>(() => session.InvokeHandle("new_object", []));
        session.Dispose();
    }

    [Fact]
    public void AutomaticOwnershipModeReleasesTemporariesAndGraphs()
    {
        using var session = OpenSession("aom-auto-yenscript.wasm");
        var heap = session.Heap;

        for (var i = 0; i < 1_000; i++)
        {
            var root = session.InvokeHandle("makePair", []);

            if (i == 0)
            {
                Assert.Equal(2, heap.Stats.LiveObjects);
                var child = session.InvokeHandle("childOf", [root]);
                heap.Release(child);
            }

            heap.Release(root);
            Assert.Equal(0, heap.Stats.LiveObjects);
        }

        var stats = heap.Stats;
        Assert.Equal(0, stats.LiveObjects);
        Assert.True(stats.SlotsAllocated < 20);
        Assert.True(stats.SlotsReused > 1_000);

        var replaced = session.InvokeHandle("replaceChild", []);
        Assert.Equal(2, heap.Stats.LiveObjects);
        var replacedChild = session.InvokeHandle("childOf", [replaced]);
        heap.Release(replacedChild);
        heap.Release(replaced);
        Assert.Equal(0, heap.Stats.LiveObjects);

        var looped = session.InvokeHandle("makeAfterLoop", []);
        Assert.Equal(2, heap.Stats.LiveObjects);
        heap.Release(looped);
        Assert.Equal(0, heap.Stats.LiveObjects);

        session.InvokeVoid("discardPair", []);
        Assert.Equal(0, heap.Stats.LiveObjects);

        Assert.Equal(1, session.Invoke("handlesInTable", []));
        Assert.Equal(0, heap.Stats.LiveObjects);
    }

    [Fact]
    public void AutomaticOwnershipModeManagesTablesAndStringsWithoutAom()
    {
        using var session =
            new AomSession(
                File.ReadAllBytes(Fixture("auto-yenscript.wasm")),
                2_000_000_000,
                2,
                1_000,
                new StringWriter(),
                new StringWriter());

        Assert.Equal(11, session.Invoke("aliasCheck", []));
        Assert.Equal(4, session.Invoke("stringsCheck", []));
        Assert.Equal(15, session.Invoke("chainedGet", []));
        Assert.Equal(49_950_000, session.Invoke("churnTables", []));
        Assert.Equal(600_000, session.Invoke("churnStrings", []));
        Assert.Equal(2, session.Invoke("useMakeTable", []));
        Assert.Equal(4, session.Invoke("useMakeString", []));
        Assert.Equal(0, session.Heap.Stats.LiveObjects);
    }

    [Fact]
    public void YenscriptCompiledModuleUsesAomWithoutCompilerChanges()
    {
        using var session = OpenSession("aom-yenscript.wasm");
        var heap = session.Heap;
        var roots = heap.CreateRootSet();
        var cycle = session.InvokeHandle("makeCycle", []);
        Assert.Equal(0, session.Invoke("kindOf", [cycle]));
        roots.Add(cycle);
        Assert.Equal(2, heap.Stats.LiveObjects);

        var greeting = session.InvokeHandle("makeGreeting", []);
        Assert.Equal(2, session.Invoke("kindOf", [greeting]));
        Assert.Equal(5, session.Invoke("stringLength", [greeting]));
        heap.Release(greeting);

        var table = session.InvokeHandle("buildTable", []);
        Assert.Equal(1, session.Invoke("kindOf", [table]));
        Assert.Equal(2, session.Invoke("arrayLength", [table]));
        heap.Release(table);

        roots.Clear();
        Assert.Equal(0, heap.Stats.LiveObjects);

        var root = session.InvokeHandle("makeCycle", []);
        roots.Add(root);

        for (var i = 0; i < 5_000; i++)
        {
            var result = session.InvokeHandle("step", [root]);
            heap.Release(result);
        }

        var stats = heap.Stats;
        Assert.Equal(3, stats.LiveObjects);
        roots.Clear();
        Assert.Equal(0, heap.Stats.LiveObjects);

        var linkedRoot = session.InvokeHandle("makeCycle", []);
        roots.Add(linkedRoot);

        for (var i = 0; i < 100; i++)
        {
            var result = session.InvokeHandle("linkedStep", [linkedRoot]);
            heap.Release(result);
        }

        Assert.Equal(3, heap.Stats.LiveObjects);
        roots.Clear();
        Assert.Equal(0, heap.Stats.LiveObjects);

        var voidRoot = session.InvokeHandle("makeCycle", []);
        roots.Add(voidRoot);

        for (var i = 0; i < 100; i++)
            session.InvokeVoid("linkedStepVoid", [voidRoot]);

        Assert.Equal(3, heap.Stats.LiveObjects);
        roots.Clear();
        Assert.Equal(0, heap.Stats.LiveObjects);
    }

    [Fact]
    public void LegacyRunnerStillRunsModulesThatImportAom()
    {
        var error = Runtime.runWith(File.ReadAllBytes(Fixture("aom-api.wasm")), 1_000_000, 64,
            new StringWriter(), new StringWriter());

        Assert.Null(error);
    }
}
