using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace CryptDrive.Windows;

/// <summary>
/// The little of the Windows Runtime CryptDrive calls (the Store's durable add-on license and purchase, the package's
/// startup task, how the package was activated), straight through its ABI: activation factories, HSTRINGs, a method by
/// its slot in the interface's table (after IInspectable's six), and waiting for an IAsyncOperation by asking its
/// IAsyncInfo. The slots and interface IDs are those of the Windows SDK's headers (windows.services.store.idl,
/// windows.services.store.h, windows.applicationmodel.idl, windows.applicationmodel.activation.idl, AsyncInfo.idl);
/// the C# projection of the Windows SDK (24 MB, and a TargetFramework with a Windows version) is not needed for these
/// few calls (as <see cref="SyncRootManager"/>). Everything here is called on a thread-pool (multithreaded) apartment.
/// </summary>
internal static unsafe class WinRt
{
    public static readonly Guid IUnknown = new("00000000-0000-0000-C000-000000000046");
    public static readonly Guid IInspectable = new("af86e2e0-b12d-4c6a-9c5a-d7aa65101e90");
    public static readonly Guid IAgileObject = new("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90");
    public static readonly Guid IAsyncInfo = new("00000036-0000-0000-C000-000000000046");

    /// <summary>The first slot after IInspectable's QueryInterface, AddRef, Release, GetIids, GetRuntimeClassName, GetTrustLevel.</summary>
    public const int FirstMethod = 6;

    // IAsyncInfo: Id, Status, ErrorCode, Cancel, Close.
    private const int AsyncInfoStatus = FirstMethod + 1, AsyncInfoErrorCode = FirstMethod + 2, AsyncInfoCancel = FirstMethod + 3;
    // IAsyncOperation<T>: put_Completed, get_Completed, GetResults.
    private const int AsyncOperationGetResults = FirstMethod + 2;
    // IAsyncOperationWithProgress<TResult, TProgress>: put_Progress, get_Progress, put_Completed, get_Completed, GetResults.
    internal const int AsyncOperationWithProgressPutProgress = FirstMethod;
    internal const int AsyncOperationWithProgressGetResults = FirstMethod + 4;

    private enum AsyncStatus { Started = 0, Completed = 1, Canceled = 2, Error = 3 }

    private static int _mtaPinned;

    /// <summary>Keep the process MTA available for Windows Runtime objects.</summary>
    private static void PinMta()
    {
        if (Interlocked.CompareExchange(ref _mtaPinned, 1, 0) == 0 && CoIncrementMTAUsage(out _) < 0)
            Volatile.Write(ref _mtaPinned, 0);
    }

    internal readonly ref struct ComScope
    {
        private readonly bool _initialized;

        public ComScope()
        {
            PinMta();
            _initialized = CoInitializeEx(0, 0) is 0 or 1;
        }

        public void Dispose() { if (_initialized) CoUninitialize(); }
    }

    /// <summary>A class's activation factory (or statics) as the interface <paramref name="interfaceId"/>; released by the caller.</summary>
    public static nint Factory(string className, Guid interfaceId)
    {
        PinMta();
        var name = HString(className);
        try
        {
            Check(RoGetActivationFactory(name, &interfaceId, out var factory), $"RoGetActivationFactory({className})");
            if (factory == 0) throw new COMException($"RoGetActivationFactory({className}) returned null.");
            return factory;
        }
        finally { WindowsDeleteString(name); }
    }

    public static nint HString(string value)
    {
        nint text;
        fixed (char* chars = value) Check(WindowsCreateString(chars, value.Length, &text), "WindowsCreateString");
        return text;
    }

    /// <summary>The text of an HSTRING (which is deleted).</summary>
    public static string TakeString(nint hstring)
    {
        if (hstring == 0) return "";
        try
        {
            uint length;
            var buffer = WindowsGetStringRawBuffer(hstring, &length);
            return buffer is null ? "" : new string(buffer, 0, (int)length);
        }
        finally { WindowsDeleteString(hstring); }
    }

    public static void Release(nint instance)
    {
        if (instance != 0) Marshal.Release(instance);
    }

    private static void* Slot(nint instance, int slot)
    {
        if (instance == 0) throw new COMException("Null COM interface pointer.");
        return (*(void***)instance)[slot];
    }

    /// <summary>A method that gives one interface pointer (a getter, or a method without arguments that starts an operation).</summary>
    public static nint CallForPointer(nint instance, int slot, string what)
    {
        nint result;
        Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(instance, slot))(instance, &result), what);
        return result;
    }

    /// <summary>A method that takes an HSTRING and gives one interface pointer (such as an operation started for an ID).</summary>
    public static nint CallForPointer(nint instance, int slot, string argument, string what)
    {
        var text = HString(argument);
        try { return CallForPointer(instance, slot, text, what); }
        finally { WindowsDeleteString(text); }
    }

    /// <summary>A method that takes one interface pointer (or handle) and gives one interface pointer.</summary>
    public static nint CallForPointer(nint instance, int slot, nint argument, string what)
    {
        nint result;
        Check(((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)Slot(instance, slot))(instance, argument, &result), what);
        return result;
    }

    /// <summary>A method that takes two interface pointers (or handles) and gives one interface pointer.</summary>
    public static nint CallForPointer(nint instance, int slot, nint first, nint second, string what)
    {
        nint result;
        Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, nint*, int>)Slot(instance, slot))(instance, first, second, &result), what);
        return result;
    }

    /// <summary>A method that takes a 32-bit unsigned index and gives one interface pointer (such as IVectorView.GetAt).</summary>
    public static nint CallForPointerAt(nint instance, int slot, uint index, string what)
    {
        nint result;
        Check(((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(instance, slot))(instance, index, &result), what);
        return result;
    }

    /// <summary>A getter of a 32-bit value (an enum, an HRESULT).</summary>
    public static int CallForInt32(nint instance, int slot, string what)
    {
        int result;
        Check(((delegate* unmanaged[Stdcall]<nint, int*, int>)Slot(instance, slot))(instance, &result), what);
        return result;
    }

    /// <summary>A getter of a 64-bit value or 8-byte struct (such as Windows.ApplicationModel.PackageVersion).</summary>
    public static ulong CallForUInt64(nint instance, int slot, string what)
    {
        ulong result;
        Check(((delegate* unmanaged[Stdcall]<nint, ulong*, int>)Slot(instance, slot))(instance, &result), what);
        return result;
    }

    /// <summary>A getter of a WinRT boolean (one byte).</summary>
    public static bool CallForBoolean(nint instance, int slot, string what)
    {
        byte result;
        Check(((delegate* unmanaged[Stdcall]<nint, byte*, int>)Slot(instance, slot))(instance, &result), what);
        return result != 0;
    }

    /// <summary>A getter of a WinRT HSTRING (returned as a managed string and deleted).</summary>
    public static string CallForString(nint instance, int slot, string what)
    {
        nint hstring;
        Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(instance, slot))(instance, &hstring), what);
        return TakeString(hstring);
    }

    /// <summary>Subscribes a WinRT event handler and returns its EventRegistrationToken.</summary>
    public static long AddHandler(nint instance, int slot, nint handler, string what)
    {
        long token;
        Check(((delegate* unmanaged[Stdcall]<nint, nint, long*, int>)Slot(instance, slot))(instance, handler, &token), what);
        return token;
    }

    /// <summary>Calls a COM method taking one handle (such as IInitializeWithWindow.Initialize(HWND)), returning its raw HRESULT.</summary>
    public static int CallWithHandle(nint instance, int slot, nint handle) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, int>)Slot(instance, slot))(instance, handle);

    /// <summary>A method without arguments or results.</summary>
    public static void Call(nint instance, int slot, string what) =>
        Check(((delegate* unmanaged[Stdcall]<nint, int>)Slot(instance, slot))(instance), what);

    /// <summary>
    /// Waits for an IAsyncOperation (which is released) and gives its result, an interface pointer the caller releases.
    /// </summary>
    public static nint WaitForPointer(nint operation, TimeSpan timeout, CancellationToken cancellation, string what)
    {
        try
        {
            Wait(operation, timeout, cancellation, what);
            return CallForPointer(operation, AsyncOperationGetResults, what);
        }
        finally { Release(operation); }
    }

    /// <summary>
    /// Waits for an IAsyncOperationWithProgress (which is released) and gives its result, an interface pointer the caller releases.
    /// When <paramref name="progressHandler"/> is non-zero, attaches it via <c>put_Progress</c> before waiting.
    /// </summary>
    public static nint WaitForPointerWithProgress(
        nint operation,
        TimeSpan timeout,
        CancellationToken cancellation,
        string what,
        nint progressHandler = 0)
    {
        try
        {
            if (operation != 0 && progressHandler != 0)
            {
                var hr = CallWithHandle(operation, AsyncOperationWithProgressPutProgress, progressHandler);
                if (hr < 0) Console.Error.WriteLine($"{what} put_Progress failed (0x{hr:X8}).");
            }
            Wait(operation, timeout, cancellation, what);
            return CallForPointer(operation, AsyncOperationWithProgressGetResults, what);
        }
        finally { Release(operation); }
    }

    /// <summary>Waits for an IAsyncOperation of a 32-bit value (an enum), which is released.</summary>
    public static int WaitForInt32(nint operation, TimeSpan timeout, CancellationToken cancellation, string what)
    {
        try
        {
            Wait(operation, timeout, cancellation, what);
            return CallForInt32(operation, AsyncOperationGetResults, what);
        }
        finally { Release(operation); }
    }

    /// <summary>
    /// Asks the operation's IAsyncInfo until it is over: a short look first (most answer at once), then less often (a
    /// purchase waits for the user). Canceled or timed out, the operation is canceled; an error is thrown with its HRESULT.
    /// </summary>
    private static void Wait(nint operation, TimeSpan timeout, CancellationToken cancellation, string what)
    {
        if (operation == 0) throw new COMException($"{what} returned null.");
        var iid = IAsyncInfo;
        Check(Marshal.QueryInterface(operation, in iid, out var info), $"{what} (IAsyncInfo)");
        try
        {
            var deadline = DateTime.UtcNow + timeout;
            for (var round = 0; ; round++)
            {
                var status = (AsyncStatus)CallForInt32(info, AsyncInfoStatus, what);
                if (status == AsyncStatus.Completed) return;
                if (status == AsyncStatus.Canceled) throw new OperationCanceledException($"{what} was canceled.");
                if (status == AsyncStatus.Error)
                {
                    var error = CallForInt32(info, AsyncInfoErrorCode, what);
                    throw new COMException($"{what} failed (0x{error:X8}).", error);
                }
                if (cancellation.IsCancellationRequested || DateTime.UtcNow >= deadline)
                {
                    try { Call(info, AsyncInfoCancel, what); }
                    catch (COMException) { }
                    cancellation.ThrowIfCancellationRequested();
                    throw new TimeoutException($"{what} did not finish in {timeout.TotalSeconds:0} seconds.");
                }
                Thread.Sleep(round < 20 ? 10 : 100);
            }
        }
        finally { Release(info); }
    }

    public static void Check(int result, string what)
    {
        if (result < 0) throw new COMException($"{what} failed (0x{result:X8}).", result);
    }

    [DllImport("combase.dll")] internal static extern int WindowsCreateString(char* text, int length, nint* hstring);
    [DllImport("combase.dll")] internal static extern int WindowsDeleteString(nint hstring);
    [DllImport("combase.dll")] private static extern char* WindowsGetStringRawBuffer(nint hstring, uint* length);
    [DllImport("combase.dll")] private static extern int RoGetActivationFactory(nint className, Guid* interfaceId, out nint factory);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();
    [DllImport("ole32.dll")] private static extern int CoInitializeEx(nint reserved, uint flags);
    [DllImport("ole32.dll")] private static extern int CoIncrementMTAUsage(out nint cookie);
}

/// <summary>
/// A Windows Runtime event handler (a delegate interface with one Invoke(sender, args)) made by hand: a COM object of
/// its own (its table, a count of references, the action and the delegate's interface ID), agile so the event can call
/// it from any thread. The action runs on the thread the event comes on; it is kept until the last reference goes.
/// </summary>
internal static unsafe class WinRtEventHandler
{
    private struct Instance
    {
        public void** Table;
        public int References;
        public nint Action;
        public Guid DelegateId;
    }

    private static readonly void** Table = CreateTable();

    private static void** CreateTable()
    {
        var table = (void**)NativeMemory.Alloc(4, (nuint)sizeof(void*));
        table[0] = (delegate* unmanaged[Stdcall]<Instance*, Guid*, nint*, int>)&QueryInterface;
        table[1] = (delegate* unmanaged[Stdcall]<Instance*, uint>)&AddRef;
        table[2] = (delegate* unmanaged[Stdcall]<Instance*, uint>)&Release;
        table[3] = (delegate* unmanaged[Stdcall]<Instance*, nint, nint, int>)&Invoke;
        return table;
    }

    /// <summary>A handler for the delegate <paramref name="delegateId"/>; the caller holds its one reference (released with <see cref="WinRt.Release"/>).</summary>
    public static nint Create(Guid delegateId, Action action) =>
        Create(delegateId, (_, _) => action());

    /// <summary>A handler for a two-argument TypedEventHandler delegate receiving raw (sender, args) interface pointers.</summary>
    public static nint Create(Guid delegateId, Action<nint, nint> action)
    {
        var instance = (Instance*)NativeMemory.Alloc((nuint)sizeof(Instance));
        instance->Table = Table;
        instance->References = 1;
        instance->Action = GCHandle.ToIntPtr(GCHandle.Alloc(action));
        instance->DelegateId = delegateId;
        return (nint)instance;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int QueryInterface(Instance* self, Guid* iid, nint* result)
    {
        if (*iid == WinRt.IUnknown || *iid == WinRt.IAgileObject || *iid == self->DelegateId)
        {
            Interlocked.Increment(ref self->References);
            *result = (nint)self;
            return 0;
        }
        *result = 0;
        return unchecked((int)0x80004002); // E_NOINTERFACE
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint AddRef(Instance* self) => (uint)Interlocked.Increment(ref self->References);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint Release(Instance* self)
    {
        var left = Interlocked.Decrement(ref self->References);
        if (left == 0)
        {
            GCHandle.FromIntPtr(self->Action).Free();
            NativeMemory.Free(self);
        }
        return (uint)left;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Invoke(Instance* self, nint sender, nint args)
    {
        try { ((Action<nint, nint>)GCHandle.FromIntPtr(self->Action).Target!)(sender, args); }
        catch (Exception error) { Console.Error.WriteLine($"A Windows event handler failed: {error.Message}"); }
        return 0;
    }
}

/// <summary>
/// A list of strings handed to the Windows Runtime as IIterable&lt;HSTRING&gt; (the Store's product kinds and Store IDs), made
/// by hand as <see cref="WinRtEventHandler"/>. The iterable and the iterators it gives are the same kind of object (the
/// strings, a count of references, the interface ID it answers to) with a table each; every HSTRING given out is a new one
/// that the caller deletes. Interface IDs and slots: windows.services.store.h (__FIIterable_1_HSTRING, __FIIterator_1_HSTRING).
/// </summary>
internal static unsafe class WinRtStringIterable
{
    public static readonly Guid Iterable = new("e2fcc7c1-3bfc-5a0b-b2b0-72e769d1cb7e");
    public static readonly Guid Iterator = new("8c304ebb-6615-50a4-8829-879ecd443236");

    private struct Instance
    {
        public void** Table;
        public int References;
        public nint Items;
        public int Position;
        public Guid InterfaceId;
    }

    // IIterable<HSTRING>: +0 First. IIterator<HSTRING>: +0 get_Current, +1 get_HasCurrent, +2 MoveNext, +3 GetMany.
    private static readonly void** IterableTable = CreateTable((delegate* unmanaged[Stdcall]<Instance*, nint*, int>)&First);
    private static readonly void** IteratorTable = CreateTable(
        (delegate* unmanaged[Stdcall]<Instance*, nint*, int>)&GetCurrent,
        (delegate* unmanaged[Stdcall]<Instance*, byte*, int>)&GetHasCurrent,
        (delegate* unmanaged[Stdcall]<Instance*, byte*, int>)&MoveNext,
        (delegate* unmanaged[Stdcall]<Instance*, uint, nint*, uint*, int>)&GetMany);

    private static void** CreateTable(void* first, void* second = null, void* third = null, void* fourth = null)
    {
        var table = (void**)NativeMemory.Alloc(WinRt.FirstMethod + 4, (nuint)sizeof(void*));
        table[0] = (delegate* unmanaged[Stdcall]<Instance*, Guid*, nint*, int>)&QueryInterface;
        table[1] = (delegate* unmanaged[Stdcall]<Instance*, uint>)&AddRef;
        table[2] = (delegate* unmanaged[Stdcall]<Instance*, uint>)&Release;
        table[3] = (delegate* unmanaged[Stdcall]<Instance*, uint*, Guid**, int>)&GetIids;
        table[4] = (delegate* unmanaged[Stdcall]<Instance*, nint*, int>)&GetRuntimeClassName;
        table[5] = (delegate* unmanaged[Stdcall]<Instance*, int*, int>)&GetTrustLevel;
        table[6] = first;
        table[7] = second;
        table[8] = third;
        table[9] = fourth;
        return table;
    }

    /// <summary>The strings as an IIterable&lt;HSTRING&gt;; the caller holds its one reference (released with <see cref="WinRt.Release"/>).</summary>
    public static nint Create(params string[] items) => Create(IterableTable, Iterable, items);

    private static nint Create(void** table, Guid interfaceId, string[] items)
    {
        var instance = (Instance*)NativeMemory.Alloc((nuint)sizeof(Instance));
        instance->Table = table;
        instance->References = 1;
        instance->Items = GCHandle.ToIntPtr(GCHandle.Alloc(items));
        instance->Position = 0;
        instance->InterfaceId = interfaceId;
        return (nint)instance;
    }

    private static string[] Items(Instance* self) => (string[])GCHandle.FromIntPtr(self->Items).Target!;

    private static int NewString(string value, nint* result)
    {
        *result = 0;
        fixed (char* chars = value) return WinRt.WindowsCreateString(chars, value.Length, result);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int QueryInterface(Instance* self, Guid* iid, nint* result)
    {
        if (*iid == WinRt.IUnknown || *iid == WinRt.IInspectable || *iid == WinRt.IAgileObject || *iid == self->InterfaceId)
        {
            Interlocked.Increment(ref self->References);
            *result = (nint)self;
            return 0;
        }
        *result = 0;
        return unchecked((int)0x80004002); // E_NOINTERFACE
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint AddRef(Instance* self) => (uint)Interlocked.Increment(ref self->References);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint Release(Instance* self)
    {
        var left = Interlocked.Decrement(ref self->References);
        if (left == 0)
        {
            GCHandle.FromIntPtr(self->Items).Free();
            NativeMemory.Free(self);
        }
        return (uint)left;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int GetIids(Instance* self, uint* count, Guid** iids)
    {
        *count = 0;
        *iids = (Guid*)CoTaskMemAlloc((nuint)sizeof(Guid)); // freed by the caller
        if (*iids is null) return unchecked((int)0x8007000E); // E_OUTOFMEMORY
        **iids = self->InterfaceId;
        *count = 1;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int GetRuntimeClassName(Instance* self, nint* name) =>
        NewString($"Windows.Foundation.Collections.{(self->InterfaceId == Iterable ? "IIterable" : "IIterator")}`1<String>", name);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int GetTrustLevel(Instance* self, int* level)
    {
        *level = 0; // BaseTrust
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int First(Instance* self, nint* iterator)
    {
        *iterator = Create(IteratorTable, Iterator, Items(self));
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int GetCurrent(Instance* self, nint* result)
    {
        *result = 0;
        var items = Items(self);
        return self->Position < items.Length ? NewString(items[self->Position], result) : unchecked((int)0x8000000B); // E_BOUNDS
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int GetHasCurrent(Instance* self, byte* result)
    {
        *result = (byte)(self->Position < Items(self).Length ? 1 : 0);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int MoveNext(Instance* self, byte* result)
    {
        var length = Items(self).Length;
        if (self->Position < length) self->Position++;
        *result = (byte)(self->Position < length ? 1 : 0);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int GetMany(Instance* self, uint capacity, nint* results, uint* count)
    {
        if (count is null) return unchecked((int)0x80004003); // E_POINTER
        *count = 0;
        if (capacity > 0 && results is null) return unchecked((int)0x80004003); // E_POINTER
        NativeMemory.Clear(results, (nuint)capacity * (nuint)sizeof(nint));
        var items = Items(self);
        var copied = 0;
        for (; copied < capacity && self->Position + copied < items.Length; copied++)
        {
            var result = NewString(items[self->Position + copied], &results[copied]);
            if (result >= 0) continue;
            while (copied > 0)
            {
                _ = WinRt.WindowsDeleteString(results[--copied]);
                results[copied] = 0;
            }
            return result;
        }
        self->Position += copied;
        *count = (uint)copied;
        return 0;
    }

    [DllImport("ole32.dll")] private static extern void* CoTaskMemAlloc(nuint size);
}
