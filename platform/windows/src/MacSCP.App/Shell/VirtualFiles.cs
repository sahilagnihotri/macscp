using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using MacSCP.App.Models;
using MacSCP.Core;
using MacSCP.Core.Transfers;
using Microsoft.Win32.SafeHandles;

namespace MacSCP.App.Shell;

/// <summary>
/// Files of the server as Explorer takes them from a drag: a list of names, and a stream for each file. Explorer copies
/// in the background and shows its own window with progress and Cancel. Nothing is read before the mouse button is released.
/// </summary>
/// <remarks>
/// Calls of another program arrive on the thread the object was handed out from. On the UI thread our window would hang while
/// a stream waits for the server, so <see cref="OnWorkers"/> hands it out from a worker thread. The base class is needed for that:
/// without it .NET gives every thread of this process the object itself.
/// </remarks>
internal sealed unsafe class VirtualFiles(OfferedFiles files) : StandardOleMarshalObject, IDataObject, IDataObjectAsyncCapability
{
    internal const int FormatError = unchecked((int)0x80040064), IndexError = unchecked((int)0x80040068), MediumError = unchecked((int)0x80040069), NotSupported = unchecked((int)0x80040003);
    internal const int DescriptorSize = 592;
    internal static readonly short Descriptor = Format("FileGroupDescriptorW"), Contents = Format("FileContents"), Preferred = Format("Preferred DropEffect"), Zone = Format("ZoneIdentifier");
    private const int Copy = 1, Internet = 3;

    private volatile bool _dropped, _running;
    private volatile SafeWaitHandle? _taker;   // The process that copies.

    /// <summary>The pane of this program whose files are being dragged right now. Only for our own windows: they use the queue.</summary>
    public static PaneModel? From { get; private set; }

    private static short Format(string name) => (short)System.Windows.DataFormats.GetDataFormat(name).Id;

    /// <summary>Returns when the drag has ended. Explorer may still be copying then.</summary>
    public static void Drag(OfferedFiles files, PaneModel from)
    {
        var data = new VirtualFiles(files);
        nint pointer = data.OnWorkers();
        From = from;
        try { Marshal.ThrowExceptionForHR(DoDragDrop(pointer, new Source(data), Copy, out _)); }   // Copy is all we allow: the original stays.
        finally
        {
            From = null;
            Marshal.Release(pointer);
            if (!data._running) files.Rest();   // Taken at once, or not at all.
        }
    }

    /// <summary>A reference for the thread that calls. What is called through it runs on worker threads. The caller releases it.</summary>
    internal nint OnWorkers()
    {
        var id = typeof(IDataObject).GUID;
        nint stream = Task.Run(() =>
        {
            nint own = Marshal.GetIUnknownForObject(this);
            try { Marshal.ThrowExceptionForHR(CoMarshalInterThreadInterfaceInStream(in id, own, out nint s)); return s; }
            finally { Marshal.Release(own); }
        }).GetAwaiter().GetResult();
        Marshal.ThrowExceptionForHR(CoGetInterfaceAndReleaseStream(stream, in id, out nint pointer));
        return pointer;
    }

    /// <summary>The mouse button was released over something that takes the files. From now on the server may be asked.</summary>
    internal void Dropped() => _dropped = true;

    // ---- what is offered

    public int QueryGetData(ref FORMATETC f)
    {
        if (files.Top.Count == 0 || f.cfFormat != Descriptor && f.cfFormat != Contents && f.cfFormat != Preferred && f.cfFormat != Zone || f.dwAspect != DVASPECT.DVASPECT_CONTENT) return FormatError;
        return (f.tymed & (f.cfFormat == Contents ? TYMED.TYMED_ISTREAM : TYMED.TYMED_HGLOBAL)) != 0 ? 0 : MediumError;
    }

    public IEnumFORMATETC EnumFormatEtc(DATADIR direction)
    {
        if (direction != DATADIR.DATADIR_GET) throw new NotImplementedException();
        FORMATETC[] all = files.Top.Count == 0 ? [] : [Offer(Descriptor, TYMED.TYMED_HGLOBAL), Offer(Contents, TYMED.TYMED_ISTREAM), Offer(Preferred, TYMED.TYMED_HGLOBAL), Offer(Zone, TYMED.TYMED_HGLOBAL)];
        Marshal.ThrowExceptionForHR(SHCreateStdEnumFmtEtc(all.Length, all, out var list));
        return list;
        static FORMATETC Offer(short format, TYMED medium) => new() { cfFormat = format, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = -1, tymed = medium };
    }

    public void GetData(ref FORMATETC f, out STGMEDIUM medium)
    {
        medium = default;
        int problem = QueryGetData(ref f);
        if (problem != 0) throw new COMException(null, problem);
        try
        {
            if (f.cfFormat == Contents)
            {
                if (!_dropped) throw new COMException(null, FormatError);
                var all = files.ListAsync().GetAwaiter().GetResult();
                int index = f.lindex == -1 && all.Count == 1 ? 0 : f.lindex;
                if (index < 0 || index >= all.Count || all[index].Entry.IsDirectory) throw new COMException(null, IndexError);
                medium = new() { tymed = TYMED.TYMED_ISTREAM, unionmember = Marshal.GetComInterfaceForObject<FileStreamOut, IStreamOut>(new(files.Open(all[index]))) };
            }
            else medium = new() { tymed = TYMED.TYMED_HGLOBAL, unionmember = f.cfFormat == Preferred ? Memory(4, m => *(int*)m = Copy) : f.cfFormat == Zone ? Zones() : Describe() };
        }
        catch (Exception e) when (e is MacScpException or OperationCanceledException) { throw new COMException(e.Message, FileStreamOut.Code(e)); }
    }

    // Before the drop only the names on screen, because a drag passes over many windows and the server is not asked for each.
    private IReadOnlyList<OfferedItem> Items() => _dropped ? files.ListAsync().GetAwaiter().GetResult() : files.Top;

    // One number for each item of the list, also for folders. Microsoft does not describe the format. Seen on Windows 11: the shell asks once
    // and marks the file with the number at its own place, so a single number marks only the first item.
    private nint Zones()
    {
        int count = Items().Count;
        return Memory(4L * count, m => new Span<int>(m, count).Fill(Internet));
    }

    private nint Describe()
    {
        var items = Items();
        return Memory(4 + (long)DescriptorSize * items.Count, m =>
        {
            *(int*)m = items.Count;
            for (int i = 0; i < items.Count; i++) Write(new(m + 4 + (long)DescriptorSize * i, DescriptorSize), items[i]);
        });
    }

    // FILEDESCRIPTORW: flags at 0, attributes at 36, time of the last change at 56, size at 64 (high) and 68 (low), name at 72.
    private static void Write(Span<byte> to, OfferedItem item)
    {
        const uint Attributes = 0x4, WriteTime = 0x20, Size = 0x40, Progress = 0x4000, Unicode = 0x80000000;
        uint flags = Attributes | Progress | Unicode;
        var e = item.Entry;
        BitConverter.TryWriteBytes(to[36..], (uint)(e.IsDirectory ? FileAttributes.Directory : FileAttributes.Normal));
        if (e.Modified.UtcDateTime.Year > 1601) { flags |= WriteTime; BitConverter.TryWriteBytes(to[56..], e.Modified.ToFileTime()); }
        if (!e.IsDirectory)
        {
            flags |= Size;
            BitConverter.TryWriteBytes(to[64..], (uint)(e.Size >> 32));
            BitConverter.TryWriteBytes(to[68..], (uint)e.Size);
        }
        BitConverter.TryWriteBytes(to, flags);
        // The names were checked part by part. A mistake there must not become a file outside the folder of the drop.
        if (item.Name.Length > OfferedFiles.MaxName || item.Name.Split('\\').Any(n => Core.Files.WindowsNames.Problem(n) is not null)) throw MacScpException.Local($"\"{item.Name}\" is not a name for Windows");
        MemoryMarshal.AsBytes(item.Name.AsSpan()).CopyTo(to[72..]);
    }

    private delegate void Fill(byte* memory);

    private static nint Memory(long size, Fill fill)
    {
        nint handle = GlobalAlloc(0x42, (nuint)size);   // Movable, filled with zeros.
        if (handle == 0) throw new OutOfMemoryException();
        try { fill((byte*)GlobalLock(handle)); GlobalUnlock(handle); return handle; }
        catch { GlobalUnlock(handle); GlobalFree(handle); throw; }
    }

    public int GetCanonicalFormatEtc(ref FORMATETC formatIn, out FORMATETC formatOut) { formatOut = default; return unchecked((int)0x80004001); }
    public void GetDataHere(ref FORMATETC format, ref STGMEDIUM medium) => throw new NotImplementedException();
    public void SetData(ref FORMATETC formatIn, ref STGMEDIUM medium, bool release) => throw new NotImplementedException();
    public int DAdvise(ref FORMATETC format, ADVF advf, IAdviseSink sink, out int connection) { connection = 0; return NotSupported; }
    public void DUnadvise(int connection) => throw new COMException(null, NotSupported);
    public int EnumDAdvise(out IEnumSTATDATA? list) { list = null; return NotSupported; }

    // ---- copying in the background

    void IDataObjectAsyncCapability.SetAsyncMode(int yes) { }
    void IDataObjectAsyncCapability.GetAsyncMode(out int yes) => yes = -1;
    void IDataObjectAsyncCapability.StartOperation(nint context) { _taker = Caller(); _running = true; files.Taker = IsCopying; files.Taken(); }
    void IDataObjectAsyncCapability.InOperation(out int yes) => yes = _running ? -1 : 0;
    /// <summary>Also after Cancel in the window of Explorer.</summary>
    void IDataObjectAsyncCapability.EndOperation(int result, nint context, uint effects) { _running = false; files.Rest(); }

    /// <summary>A program that crashed says no end, but its process is gone. One that waits for its user is still there.</summary>
    private bool? IsCopying() => !_running ? null : _taker is { } taker ? WaitForSingleObject(taker, 0) switch { 0 => false, 258 => true, _ => null } : null;

    /// <summary>The process whose call this thread is serving. Null when the call comes from this process, or Windows does not let us look.</summary>
    private static SafeWaitHandle? Caller()
    {
        if (I_RpcBindingInqLocalClientPID(0, out int id) != 0 || id == Environment.ProcessId) return null;
        var process = OpenProcess(0x100000, false, id);   // SYNCHRONIZE. The caller waits for us, so the number is still its own. Held open, it cannot pass to another.
        return process.IsInvalid ? null : process;
    }

    /// <summary>Decides when the drag ends: with Esc, or when the left button is released.</summary>
    internal sealed class Source(VirtualFiles data) : IDropSource
    {
        internal const int Drop = 0x40100, Cancel = 0x40101, UsualCursors = 0x40102;

        public int QueryContinueDrag(int escape, uint keys)
        {
            if (escape != 0 || (keys & 0x12) != 0) return Cancel;   // Also with another mouse button.
            if ((keys & 1) != 0) return 0;
            data.Dropped();
            return Drop;
        }
        public int GiveFeedback(uint effect) => UsualCursors;
    }

    [DllImport("ole32.dll")] private static extern int DoDragDrop(nint data, IDropSource source, int allowed, out int effect);
    [DllImport("ole32.dll")] private static extern int CoMarshalInterThreadInterfaceInStream(in Guid id, nint unknown, out nint stream);
    [DllImport("ole32.dll")] private static extern int CoGetInterfaceAndReleaseStream(nint stream, in Guid id, out nint pointer);
    [DllImport("shell32.dll")] private static extern int SHCreateStdEnumFmtEtc(int count, FORMATETC[] formats, out IEnumFORMATETC list);
    [DllImport("rpcrt4.dll")] private static extern int I_RpcBindingInqLocalClientPID(nint binding, out int process);
    [DllImport("kernel32.dll")] private static extern SafeWaitHandle OpenProcess(uint access, bool inherit, int process);
    [DllImport("kernel32.dll")] private static extern int WaitForSingleObject(SafeWaitHandle handle, int milliseconds);
    [DllImport("kernel32.dll")] private static extern nint GlobalAlloc(uint flags, nuint size);
    [DllImport("kernel32.dll")] private static extern nint GlobalLock(nint handle);
    [DllImport("kernel32.dll")] private static extern int GlobalUnlock(nint handle);
    [DllImport("kernel32.dll")] private static extern nint GlobalFree(nint handle);
}

/// <summary>An <see cref="OfferedStream"/> for programs that speak COM. An error goes to them as a code, so they know that the file is not complete.</summary>
internal sealed unsafe class FileStreamOut(OfferedStream stream) : IStreamOut
{
    private const int NotImplemented = unchecked((int)0x80004001), BadFunction = unchecked((int)0x80030001), AccessDenied = unchecked((int)0x80030005);

    /// <summary>The codes Windows has a text for.</summary>
    internal static int Code(Exception e) => unchecked((int)0x80070000) | (e switch
    {
        MacScpException { Kind: ErrorKind.NoSuchFile } => 2,           // ERROR_FILE_NOT_FOUND
        MacScpException { Kind: ErrorKind.PermissionDenied } => 5,     // ERROR_ACCESS_DENIED
        MacScpException m when OfferedFiles.IsBroken(m) => 64,         // ERROR_NETNAME_DELETED
        MacScpException { Kind: ErrorKind.AuthenticationFailed } => 1326,   // ERROR_LOGON_FAILURE
        OperationCanceledException => 1223,                            // ERROR_CANCELLED
        _ => 30,                                                       // ERROR_READ_FAULT
    });

    public int Read(byte* to, uint count, uint* read)
    {
        if (read != null) *read = 0;
        try
        {
            int got = stream.Read(new(to, (int)Math.Min(count, int.MaxValue)));
            if (read != null) *read = (uint)got;
            return got < count ? 1 : 0;   // S_FALSE: the end.
        }
        catch (Exception e) { return Code(e); }
    }

    public int Seek(long move, uint origin, long* position)
    {
        long to = move + (origin switch { 0 => 0, 1 => stream.Position, 2 => stream.Length, _ => long.MinValue / 2 });
        if (to < 0) return BadFunction;
        stream.Position = to;
        if (position != null) *position = to;
        return 0;
    }

    public int CopyTo(nint other, long count, long* read, long* written)
    {
        if (count < 0) count = long.MaxValue;   // Unsigned in COM, and "everything" is the largest number.
        long done = 0, wrote = 0;
        int result = 0;
        var buffer = new byte[256 * 1024];
        var target = (IStreamOut)Marshal.GetObjectForIUnknown(other);
        try
        {
            while (done < count)
            {
                int got = stream.Read(buffer.AsSpan(0, (int)Math.Min(buffer.Length, count - done)));
                if (got == 0) break;
                done += got;
                uint n = 0;
                fixed (byte* p = buffer) result = target.Write(p, (uint)got, &n);
                wrote += n;
                if (result < 0) break;
                if (n < got) { result = unchecked((int)0x80030070); break; }   // STG_E_MEDIUMFULL
            }
        }
        catch (Exception e) { result = Code(e); }
        if (read != null) *read = done;
        if (written != null) *written = wrote;
        return result < 0 ? result : 0;
    }

    public int Stat(out STATSTG stat, uint flags)
    {
        stat = new() { type = 2, cbSize = stream.Length, pwcsName = (flags & 1) != 0 ? null! : stream.Name[(stream.Name.LastIndexOf('\\') + 1)..] };
        return 0;
    }

    public int Write(byte* from, uint count, uint* written) => AccessDenied;
    public int SetSize(long size) => AccessDenied;
    public int Commit(uint flags) => 0;
    public int Revert() => NotImplemented;
    public int LockRegion(long offset, long count, uint kind) => BadFunction;
    public int UnlockRegion(long offset, long count, uint kind) => BadFunction;
    public int Clone(out nint copy) { copy = 0; return NotImplemented; }
}

/// <summary>IStream. The one of .NET cannot say "this is the end" or hand on an error code without an exception.</summary>
[ComImport, Guid("0000000C-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal unsafe interface IStreamOut
{
    [PreserveSig] int Read(byte* to, uint count, uint* read);
    [PreserveSig] int Write(byte* from, uint count, uint* written);
    [PreserveSig] int Seek(long move, uint origin, long* position);
    [PreserveSig] int SetSize(long size);
    [PreserveSig] int CopyTo(nint other, long count, long* read, long* written);
    [PreserveSig] int Commit(uint flags);
    [PreserveSig] int Revert();
    [PreserveSig] int LockRegion(long offset, long count, uint kind);
    [PreserveSig] int UnlockRegion(long offset, long count, uint kind);
    [PreserveSig] int Stat(out STATSTG stat, uint flags);
    [PreserveSig] int Clone(out nint copy);
}

/// <summary>With this Explorer copies on a thread of its own, and the drag ends at once.</summary>
[ComImport, Guid("3D8B0590-F691-11D2-8EA9-006097DF5BD4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IDataObjectAsyncCapability
{
    void SetAsyncMode(int yes);
    void GetAsyncMode(out int yes);
    void StartOperation(nint context);
    void InOperation(out int yes);
    void EndOperation(int result, nint context, uint effects);
}

[ComImport, Guid("00000121-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IDropSource
{
    [PreserveSig] int QueryContinueDrag(int escape, uint keys);
    [PreserveSig] int GiveFeedback(uint effect);
}
