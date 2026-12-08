using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using ComDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;

namespace Ponte;

/// <summary>Lê um pedaço de um arquivo de uma cópia oferecida: item, posição e tamanho. Menos bytes que o pedido só no fim do arquivo.</summary>
internal delegate Task<byte[]> RangeReader(int index, long offset, int count);

/// <summary>
/// 1.22.0: uma cópia grande de lá que fica na área de transferência daqui sem estar no disco. No Ctrl+V numa pasta, o
/// Windows pede cada arquivo e o Ponte o traz de lá enquanto ele copia, direto para o destino, com a janela de cópia do
/// próprio Windows. Formatos: FileGroupDescriptorW (a lista), FileContents (cada arquivo, como IStream) e Preferred DropEffect.
/// </summary>
[ComVisible(true)]
internal sealed class VirtualFiles : ComDataObject
{
    /// <summary>Maior cópia oferecida: 300 GB.</summary>
    public const long MaxBytes = 300L << 30;
    public const int MaxItems = 100_000;

    private const int DV_E_FORMATETC = unchecked((int)0x80040064), DV_E_LINDEX = unchecked((int)0x80040068);
    private const int OLE_E_ADVISENOTSUPPORTED = unchecked((int)0x80040003), E_NOTIMPL = unchecked((int)0x80004001);
    private static readonly short CfDescriptor = Format("FileGroupDescriptorW"), CfContents = Format("FileContents"), CfDropEffect = Format("Preferred DropEffect");

    private readonly OfferItem[] _items;
    private readonly RangeReader _read;
    private readonly long[] _done;
    private long _delivered, _lastRead = Stopwatch.GetTimestamp();
    private string? _error;

    public VirtualFiles(OfferItem[] items, RangeReader read)
    {
        _items = items;
        _read = read;
        _done = new long[items.Length];
        TotalBytes = items.Where(i => !i.Dir).Sum(i => i.Size);
        int top = items.Count(i => !i.Path.Contains('\\'));
        Description = top == 1 ? items.First(i => !i.Path.Contains('\\')).Path : $"{top} itens";
    }

    internal IReadOnlyList<OfferItem> Items => _items;

    /// <summary>De onde veio (a sessão), para tirar da área de transferência quando ela acabar.</summary>
    public object? Owner { get; init; }
    public long TotalBytes { get; }
    /// <summary>"arquivo.vhdx" ou "3 itens".</summary>
    public string Description { get; }
    /// <summary>Bytes já entregues ao Windows nesta colagem.</summary>
    public long Delivered => Interlocked.Read(ref _delivered);
    /// <summary>O Windows já pediu algum arquivo (houve Ctrl+V).</summary>
    public bool Started { get; private set; }
    /// <summary>Quantas vezes a colagem recomeçou do zero (a mesma cópia colada de novo depois de terminada).</summary>
    public int Round { get; private set; }
    /// <summary>O último erro ao trazer um arquivo de lá, já com o nome dele; null se não houve.</summary>
    public string? Error => Volatile.Read(ref _error);
    public double SecondsSinceRead => Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastRead)).TotalSeconds;

    internal void Add(int index, int bytes)
    {
        _done[index] += bytes;
        Interlocked.Add(ref _delivered, bytes);
        Interlocked.Exchange(ref _lastRead, Stopwatch.GetTimestamp());
    }

    internal void Fail(string message) => Volatile.Write(ref _error, message);

    // Um arquivo pedido de novo começa do zero; a colagem toda de novo (depois de terminada) zera o andamento.
    private void Begin(int index)
    {
        lock (_done)
        {
            if (Delivered >= TotalBytes && TotalBytes > 0)
            {
                Array.Clear(_done);
                Interlocked.Exchange(ref _delivered, 0);
                Round++;
            }
            Interlocked.Add(ref _delivered, -_done[index]);
            _done[index] = 0;
            Volatile.Write(ref _error, null);
            Started = true;
            Interlocked.Exchange(ref _lastRead, Stopwatch.GetTimestamp());
        }
    }

    public void GetData(ref FORMATETC format, out STGMEDIUM medium)
    {
        medium = default;
        if (format.cfFormat == CfDescriptor && (format.tymed & TYMED.TYMED_HGLOBAL) != 0)
        {
            medium.tymed = TYMED.TYMED_HGLOBAL;
            medium.unionmember = Descriptor();
        }
        else if (format.cfFormat == CfDropEffect && (format.tymed & TYMED.TYMED_HGLOBAL) != 0)
        {
            medium.tymed = TYMED.TYMED_HGLOBAL;
            medium.unionmember = Global(BitConverter.GetBytes(1)); // DROPEFFECT_COPY
        }
        else if (format.cfFormat == CfContents && (format.tymed & TYMED.TYMED_ISTREAM) != 0)
        {
            int index = format.lindex;
            if (index < 0 || index >= _items.Length || _items[index].Dir) throw new COMException("Item inexistente.", DV_E_LINDEX);
            Begin(index);
            var item = _items[index];
            medium.tymed = TYMED.TYMED_ISTREAM;
            medium.unionmember = Marshal.GetComInterfaceForObject(new RemoteStream(this, index, item, _read), typeof(IStream));
        }
        else throw new COMException("Formato não oferecido.", DV_E_FORMATETC);
    }

    public void GetDataHere(ref FORMATETC format, ref STGMEDIUM medium) => throw new COMException("", E_NOTIMPL);

    public int QueryGetData(ref FORMATETC format) =>
        (format.cfFormat == CfDescriptor || format.cfFormat == CfDropEffect) && (format.tymed & TYMED.TYMED_HGLOBAL) != 0 ? 0
        : format.cfFormat == CfContents && (format.tymed & TYMED.TYMED_ISTREAM) != 0 ? 0
        : DV_E_FORMATETC;

    public int GetCanonicalFormatEtc(ref FORMATETC formatIn, out FORMATETC formatOut)
    {
        formatOut = formatIn;
        formatOut.ptd = IntPtr.Zero;
        return 0x00040130; // DATA_S_SAMEFORMATETC
    }

    // O Windows avisa o resultado da colagem por aqui ("Performed DropEffect", "Paste Succeeded"): só é preciso liberar.
    public void SetData(ref FORMATETC formatIn, ref STGMEDIUM medium, bool release)
    {
        if (release) ReleaseStgMedium(ref medium);
    }

    public IEnumFORMATETC EnumFormatEtc(DATADIR direction)
    {
        if (direction != DATADIR.DATADIR_GET) throw new COMException("", E_NOTIMPL);
        static FORMATETC F(short cf, TYMED tymed) => new() { cfFormat = cf, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = -1, tymed = tymed };
        return new FormatEnumerator([F(CfDescriptor, TYMED.TYMED_HGLOBAL), F(CfContents, TYMED.TYMED_ISTREAM), F(CfDropEffect, TYMED.TYMED_HGLOBAL)]);
    }

    public int DAdvise(ref FORMATETC pFormatetc, ADVF advf, IAdviseSink adviseSink, out int connection)
    {
        connection = 0;
        return OLE_E_ADVISENOTSUPPORTED;
    }

    public void DUnadvise(int connection) => throw new COMException("", OLE_E_ADVISENOTSUPPORTED);

    public int EnumDAdvise(out IEnumSTATDATA? enumAdvise)
    {
        enumAdvise = null;
        return OLE_E_ADVISENOTSUPPORTED;
    }

    // FILEGROUPDESCRIPTORW: a quantidade e um FILEDESCRIPTORW (592 bytes) por item, com atributos, data, tamanho e caminho.
    private IntPtr Descriptor()
    {
        const int Size = 592;
        const int FD_ATTRIBUTES = 0x4, FD_WRITESTIME = 0x20, FD_FILESIZE = 0x40, FD_PROGRESSUI = 0x4000;
        const uint FD_UNICODE = 0x80000000;
        IntPtr handle = GlobalAlloc(0x0042, 4 + (nuint)Size * (nuint)_items.Length); // GMEM_MOVEABLE | GMEM_ZEROINIT
        if (handle == IntPtr.Zero) throw new OutOfMemoryException();
        IntPtr p = GlobalLock(handle);
        try
        {
            Marshal.WriteInt32(p, _items.Length);
            for (int i = 0; i < _items.Length; i++)
            {
                var item = _items[i];
                IntPtr d = p + 4 + Size * i;
                Marshal.WriteInt32(d, unchecked((int)(FD_UNICODE | FD_ATTRIBUTES | FD_WRITESTIME | FD_FILESIZE | FD_PROGRESSUI)));
                Marshal.WriteInt32(d + 36, item.Dir ? 0x10 : 0x80); // FILE_ATTRIBUTE_DIRECTORY / NORMAL
                Marshal.WriteInt32(d + 56, (int)item.Time);
                Marshal.WriteInt32(d + 60, (int)(item.Time >> 32));
                Marshal.WriteInt32(d + 64, item.Dir ? 0 : (int)(item.Size >> 32));
                Marshal.WriteInt32(d + 68, item.Dir ? 0 : (int)item.Size);
                string name = item.Path.Length > 259 ? item.Path[..259] : item.Path;
                for (int c = 0; c < name.Length; c++) Marshal.WriteInt16(d + 72 + 2 * c, name[c]);
            }
        }
        finally { GlobalUnlock(handle); }
        return handle;
    }

    private static IntPtr Global(byte[] data)
    {
        IntPtr handle = GlobalAlloc(0x0042, (nuint)data.Length);
        Marshal.Copy(data, 0, GlobalLock(handle), data.Length);
        GlobalUnlock(handle);
        return handle;
    }

    private static short Format(string name) => unchecked((short)RegisterClipboardFormat(name));

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormat(string name);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr handle);
    [DllImport("ole32.dll")] private static extern void ReleaseStgMedium(ref STGMEDIUM medium);
}

[ComVisible(true)]
internal sealed class FormatEnumerator(FORMATETC[] formats, int start = 0) : IEnumFORMATETC
{
    private int _at = start;

    public int Next(int celt, FORMATETC[] rgelt, int[]? pceltFetched)
    {
        int n = 0;
        while (n < celt && _at < formats.Length) rgelt[n++] = formats[_at++];
        if (pceltFetched is { Length: > 0 }) pceltFetched[0] = n;
        return n == celt ? 0 : 1;
    }

    public int Skip(int celt)
    {
        _at += celt;
        return _at <= formats.Length ? 0 : 1;
    }

    public int Reset()
    {
        _at = 0;
        return 0;
    }

    public void Clone(out IEnumFORMATETC newEnum) => newEnum = new FormatEnumerator(formats, _at);
}

/// <summary>
/// Um arquivo oferecido, lido pelo Windows enquanto copia. Os pedaços são pedidos de lá adiantados (até 2 MB à frente),
/// para a conexão não ficar parada entre uma leitura e outra; o Windows espera quando eles ainda não chegaram.
/// </summary>
[ComVisible(true)]
internal sealed class RemoteStream(VirtualFiles owner, int index, OfferItem item, RangeReader read) : IStream
{
    private const int Piece = 256 * 1024, Ahead = 8;
    private const int STG_E_READFAULT = unchecked((int)0x8003001E), STG_E_INVALIDFUNCTION = unchecked((int)0x80030001);
    private const int STG_E_ACCESSDENIED = unchecked((int)0x80030005), E_NOTIMPL = unchecked((int)0x80004001);

    private readonly Queue<(Task<byte[]> Data, int Count)> _ahead = new();
    private long _position, _requested;
    private byte[] _current = [];
    private int _currentAt;

    public void Read(byte[] pv, int cb, IntPtr pcbRead)
    {
        int done = 0;
        try
        {
            while (done < cb && _position < item.Size)
            {
                if (_currentAt == _current.Length)
                {
                    TopUp();
                    var (data, count) = _ahead.Dequeue();
                    _current = data.GetAwaiter().GetResult();
                    _currentAt = 0;
                    if (_current.Length != count) throw new IOException("o arquivo lá mudou de tamanho durante a cópia");
                    TopUp();
                }
                int n = Math.Min(cb - done, _current.Length - _currentAt);
                Buffer.BlockCopy(_current, _currentAt, pv, done, n);
                _currentAt += n;
                done += n;
                _position += n;
            }
        }
        catch (Exception ex) when (ex is not COMException)
        {
            owner.Fail($"{Path.GetFileName(item.Path)}: {ex.Message}");
            throw new COMException(ex.Message, STG_E_READFAULT);
        }
        owner.Add(index, done);
        if (pcbRead != IntPtr.Zero) Marshal.WriteInt32(pcbRead, done);
    }

    private void TopUp()
    {
        while (_ahead.Count < Ahead && _requested < item.Size)
        {
            int count = (int)Math.Min(Piece, item.Size - _requested);
            _ahead.Enqueue((read(index, _requested, count), count));
            _requested += count;
        }
    }

    public void Seek(long dlibMove, int dwOrigin, IntPtr plibNewPosition)
    {
        long target = dwOrigin switch { 0 => dlibMove, 1 => _position + dlibMove, 2 => item.Size + dlibMove, _ => -1 };
        if (target < 0) throw new COMException("", STG_E_INVALIDFUNCTION);
        if (target != _position)
        {
            // Pular para outro lugar descarta o que já vinha adiantado.
            _ahead.Clear();
            _current = [];
            _currentAt = 0;
            _position = _requested = Math.Min(target, item.Size);
        }
        if (plibNewPosition != IntPtr.Zero) Marshal.WriteInt64(plibNewPosition, target);
    }

    public void Stat(out STATSTG pstatstg, int grfStatFlag) => pstatstg = new STATSTG
    {
        type = 2, // STGTY_STREAM
        cbSize = item.Size,
        pwcsName = (grfStatFlag & 1) != 0 ? null! : Path.GetFileName(item.Path),
        mtime = new System.Runtime.InteropServices.ComTypes.FILETIME { dwLowDateTime = (int)item.Time, dwHighDateTime = (int)(item.Time >> 32) },
    };

    public void CopyTo(IStream pstm, long cb, IntPtr pcbRead, IntPtr pcbWritten)
    {
        var buffer = new byte[Piece];
        long total = 0;
        while (total < cb)
        {
            IntPtr got = Marshal.AllocCoTaskMem(4);
            try
            {
                Read(buffer, (int)Math.Min(buffer.Length, cb - total), got);
                int n = Marshal.ReadInt32(got);
                if (n == 0) break;
                pstm.Write(buffer, n, IntPtr.Zero);
                total += n;
            }
            finally { Marshal.FreeCoTaskMem(got); }
        }
        if (pcbRead != IntPtr.Zero) Marshal.WriteInt64(pcbRead, total);
        if (pcbWritten != IntPtr.Zero) Marshal.WriteInt64(pcbWritten, total);
    }

    public void Write(byte[] pv, int cb, IntPtr pcbWritten) => throw new COMException("", STG_E_ACCESSDENIED);
    public void SetSize(long libNewSize) => throw new COMException("", STG_E_ACCESSDENIED);
    public void Commit(int grfCommitFlags) { }
    public void Revert() { }
    public void LockRegion(long libOffset, long cb, int dwLockType) => throw new COMException("", E_NOTIMPL);
    public void UnlockRegion(long libOffset, long cb, int dwLockType) => throw new COMException("", E_NOTIMPL);
    public void Clone(out IStream ppstm) => throw new COMException("", E_NOTIMPL);
}

/// <summary>
/// Põe os arquivos oferecidos na área de transferência a partir de uma linha de execução só dela. É nela que o Windows
/// lê os arquivos durante a colagem, e cada leitura espera o pedaço chegar de lá: na linha da janela, isso a travaria.
/// </summary>
internal static class VirtualClipboard
{
    private static readonly object s_gate = new();
    private static SynchronizationContext? s_context;
    private static VirtualFiles? s_current;

    /// <summary>A cópia oferecida que está na área de transferência agora (ou estava, até outra coisa ser copiada).</summary>
    public static VirtualFiles? Current => Volatile.Read(ref s_current);

    internal static SynchronizationContext Context
    {
        get
        {
            lock (s_gate)
            {
                if (s_context is null) Start();
                return s_context!;
            }
        }
    }

    private static void Start()
    {
        using var ready = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            OleInitialize(IntPtr.Zero);
            s_context = new WindowsFormsSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(s_context);
            ready.Set();
            Application.Run();
        }) { IsBackground = true, Name = "Ponte: área de transferência" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();
    }

    /// <summary>Põe a cópia oferecida na área de transferência (sem esperar: a linha dela pode estar ocupada numa colagem).</summary>
    public static void Put(VirtualFiles files) => Context.Post(_ =>
    {
        if (OleSetClipboard(files) == 0) Volatile.Write(ref s_current, files);
    }, null);

    /// <summary>Tira da área de transferência a cópia oferecida que veio de <paramref name="owner"/> (qualquer uma, se nulo), se ela ainda estiver lá.</summary>
    public static void Release(object? owner, bool wait = false)
    {
        if (Current is not { } files || (owner is not null && files.Owner != owner)) return;
        var done = new ManualResetEventSlim();
        Context.Post(_ =>
        {
            if (OleIsCurrentClipboard(files) == 0) OleSetClipboard(null);
            Interlocked.CompareExchange(ref s_current, null, files);
            done.Set();
        }, null);
        if (wait) done.Wait(TimeSpan.FromSeconds(2));
    }

    [DllImport("ole32.dll")] private static extern int OleInitialize(IntPtr reserved);
    [DllImport("ole32.dll")] private static extern int OleSetClipboard(ComDataObject? data);
    [DllImport("ole32.dll")] private static extern int OleIsCurrentClipboard(ComDataObject data);
}
