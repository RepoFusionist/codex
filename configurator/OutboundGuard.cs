using System.Runtime.InteropServices;

namespace CodexProxySetup;

// Only used by the elevated installer while changing the SCM registration.
// Keep the original WFP objects in memory so rollback never depends on an
// old executable, a desktop package path or a writable settings file.
internal sealed class OutboundGuard : IDisposable
{
    // Must match third_party/proxybridge/pb_guard.h. No enumeration or
    // deletion by display name, program path or user-supplied identifier.
    private static readonly Guid Layer = new("79de148e-52d2-465a-af42-867c0493d400");
    private static readonly Guid[] Keys = Enumerable.Range(1, 4)
        .Select(i => new Guid($"79de148e-52d2-465a-af42-867c0493d4{i:x2}")).ToArray();
    private const uint MissingFilter = 0x80320003, MissingLayer = 0x80320007, AlreadyExists = 0x80320009;
    private IntPtr engine, layer;
    private readonly IntPtr[] filters = new IntPtr[Keys.Length];

    internal OutboundGuard()
    {
        Check(FwpmEngineOpen0(IntPtr.Zero, 10, IntPtr.Zero, IntPtr.Zero, out engine));
        try
        {
            Check(FwpmSubLayerGetByKey0(engine, in Layer, out layer), MissingLayer);
            for (var i = 0; i < Keys.Length; ++i)
                Check(FwpmFilterGetByKey0(engine, in Keys[i], out filters[i]), MissingFilter);
        }
        catch { Dispose(); throw; }
    }

    internal void Remove() => Replace(false);
    internal void Restore() => Replace(true);

    private void Replace(bool restore)
    {
        Check(FwpmTransactionBegin0(engine, 0));
        try
        {
            foreach (var key in Keys)
                Check(FwpmFilterDeleteByKey0(engine, in key), MissingFilter);
            if (restore && layer != IntPtr.Zero)
            {
                Check(FwpmSubLayerAdd0(engine, layer, IntPtr.Zero), AlreadyExists);
                foreach (var filter in filters)
                    if (filter != IntPtr.Zero) Check(FwpmFilterAdd0(engine, filter, IntPtr.Zero, IntPtr.Zero));
            }
            else Check(FwpmSubLayerDeleteByKey0(engine, in Layer), MissingLayer);
            Check(FwpmTransactionCommit0(engine));
        }
        catch { FwpmTransactionAbort0(engine); throw; }
    }

    private static void Check(uint code, uint allowed = 0)
    {
        if (code != 0 && code != allowed) throw new IOException($"Windows 出站保护配置失败 (0x{code:X8})");
    }

    public void Dispose()
    {
        for (var i = 0; i < filters.Length; ++i)
            if (filters[i] != IntPtr.Zero) FwpmFreeMemory0(ref filters[i]);
        if (layer != IntPtr.Zero) FwpmFreeMemory0(ref layer);
        if (engine != IntPtr.Zero) { FwpmEngineClose0(engine); engine = IntPtr.Zero; }
    }

    private const string Library = "fwpuclnt.dll";
    [DllImport(Library)] private static extern uint FwpmEngineOpen0(IntPtr server, uint auth, IntPtr identity, IntPtr session, out IntPtr handle);
    [DllImport(Library)] private static extern uint FwpmEngineClose0(IntPtr handle);
    [DllImport(Library)] private static extern uint FwpmTransactionBegin0(IntPtr handle, uint flags);
    [DllImport(Library)] private static extern uint FwpmTransactionCommit0(IntPtr handle);
    [DllImport(Library)] private static extern uint FwpmTransactionAbort0(IntPtr handle);
    [DllImport(Library)] private static extern uint FwpmFilterGetByKey0(IntPtr handle, in Guid key, out IntPtr filter);
    [DllImport(Library)] private static extern uint FwpmFilterDeleteByKey0(IntPtr handle, in Guid key);
    [DllImport(Library)] private static extern uint FwpmFilterAdd0(IntPtr handle, IntPtr filter, IntPtr security, IntPtr id);
    [DllImport(Library)] private static extern uint FwpmSubLayerGetByKey0(IntPtr handle, in Guid key, out IntPtr layer);
    [DllImport(Library)] private static extern uint FwpmSubLayerDeleteByKey0(IntPtr handle, in Guid key);
    [DllImport(Library)] private static extern uint FwpmSubLayerAdd0(IntPtr handle, IntPtr layer, IntPtr security);
    [DllImport(Library)] private static extern void FwpmFreeMemory0(ref IntPtr memory);
}
