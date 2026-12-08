using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using System.Text;
using ComDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;

namespace Ponte;

// 1.22.0: colar uma cópia oferecida como o Explorer faz no Ctrl+V, pelo alvo de soltar do próprio Windows na pasta de
// destino. O objeto fica na linha da área de transferência e é usado de outra por um representante do COM, como seria
// a partir do Explorer (sem mexer na área de transferência de verdade de quem roda o teste).
internal static partial class SelfTest
{
    private static async Task CheckPasteAsync(string dir, Checker check)
    {
        // Pasta com subpasta, um arquivo de 5 MB, um vazio, uma pasta vazia e um arquivo solto; servidos da memória, com espera.
        byte[] big = RandomNumberGenerator.GetBytes(5 << 20);
        var parts = new (OfferItem Item, byte[] Data)[]
        {
            (new("pasta", 0, Dir: true), []),
            (new(@"pasta\sub", 0, Dir: true), []),
            (new(@"pasta\sub\b.bin", big.Length), big),
            (new(@"pasta\a.txt", 4), Encoding.UTF8.GetBytes("olá")),
            (new(@"pasta\vazia", 0, Dir: true), []),
            (new(@"pasta\zero.txt", 0), []),
            (new("solto.txt", 5), Encoding.UTF8.GetBytes("solto")),
        };
        async Task<byte[]> Local(int index, long offset, int count)
        {
            await Task.Delay(1);
            var data = parts[index].Data;
            return data.AsSpan((int)offset, (int)Math.Min(count, data.Length - offset)).ToArray();
        }
        var files = new VirtualFiles([.. parts.Select(p => p.Item)], Local);
        string target = Path.Combine(dir, "colado-local");
        Directory.CreateDirectory(target);
        string? problem = await PasteAsync(files, target);
        string root = Path.Combine(target, "pasta");
        bool same = problem is null && File.ReadAllBytes(Path.Combine(root, "sub", "b.bin")).AsSpan().SequenceEqual(big)
                    && File.ReadAllText(Path.Combine(root, "a.txt")) == "olá" && File.Exists(Path.Combine(root, "zero.txt"))
                    && Directory.Exists(Path.Combine(root, "vazia")) && File.ReadAllText(Path.Combine(target, "solto.txt")) == "solto";
        check("colar pelo Windows (como o Ctrl+V do Explorer) cria as pastas e os arquivos iguais aos de lá", same,
            problem ?? string.Join(", ", Directory.EnumerateFileSystemEntries(target, "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(target, p))));
        check("o andamento da colagem chega a 100 %", files.Delivered == files.TotalBytes && files.Error is null, $"{files.Delivered} de {files.TotalBytes}");

        // Um arquivo que não pode ser lido lá: a leitura falha para o Windows e o erro fica com o nome do arquivo.
        var broken = new VirtualFiles([new("quebrado.bin", 1000)], (_, _, _) => Task.FromException<byte[]>(new IOException("sem permissão lá")));
        var format = new FORMATETC { cfFormat = unchecked((short)RegisterClipboardFormat("FileContents")), dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = 0, tymed = TYMED.TYMED_ISTREAM };
        broken.GetData(ref format, out var medium);
        var stream = (IStream)Marshal.GetObjectForIUnknown(medium.unionmember);
        Marshal.Release(medium.unionmember);
        bool failed = false;
        try { stream.Read(new byte[1000], 1000, IntPtr.Zero); }
        catch (COMException) { failed = true; }
        check("erro ao ler um arquivo lá vira erro da colagem, com o nome do arquivo", failed && broken.Error?.Contains("quebrado.bin") == true && broken.Error.Contains("sem permissão"), broken.Error ?? "sem erro");
    }

    // Pela rede: 1,5 GB copiados lá ficam oferecidos, e o Ctrl+V daqui os traz direto para a pasta, mesmo com a conexão caindo.
    private static async Task CheckOfferAsync(HostService host, ViewerSession session, string dir, Checker check)
    {
        string folder = Path.Combine(dir, "pasta oferecida");
        Directory.CreateDirectory(Path.Combine(folder, "sub", "vazia"));
        string bigFile = Path.Combine(folder, "grande-oferta.bin");
        const long size = (1L << 30) + (512L << 20);
        await using (var f = new FileStream(bigFile, FileMode.Create, FileAccess.Write))
        {
            f.Write(RandomNumberGenerator.GetBytes(1 << 20));
            f.SetLength(size);
        }
        File.WriteAllText(Path.Combine(folder, "sub", "leia.txt"), "oferecida");
        string copies = Path.Combine(Path.GetTempPath(), "Ponte", "Copiado");
        int Copies() => Directory.Exists(copies) ? Directory.EnumerateFiles(copies, "grande-oferta.bin", SearchOption.AllDirectories).Count() : 0;

        var got = new TaskCompletionSource<VirtualFiles>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnClipboard(ClipboardContent content)
        {
            if (content.Virtual is { } offered) got.TrySetResult(offered);
        }
        session.ClipboardReceived += OnClipboard;
        string target = Path.Combine(dir, "colado-de-la");
        try
        {
            await host.Current!.SendClipboardAsync(new(Files: [folder]));
            var files = await Task.WhenAny(got.Task, Task.Delay(20000)) == got.Task ? got.Task.Result : null;
            check("cópia de 1,5 GB fica oferecida: nada vem antes do Ctrl+V daqui",
                files is not null && files.TotalBytes == size + 9 && files.Delivered == 0 && Copies() == 0,
                files is null ? "não chegou" : $"{files.Description}, {files.Items.Count} itens, {FileReceiver.Size(files.TotalBytes)}");
            if (files is null) return;

            Directory.CreateDirectory(target);
            var watch = Stopwatch.StartNew();
            var paste = PasteAsync(files, target, seconds: 300);
            bool cut = await WaitAsync(() => files.Delivered > 300L << 20, 600);
            if (cut) await session.DropConnectionForTestAsync();
            string? problem = await paste;
            watch.Stop();
            string root = Path.Combine(target, "pasta oferecida"), copy = Path.Combine(root, "grande-oferta.bin");
            bool same = problem is null && File.Exists(copy) && new FileInfo(copy).Length == size && Hash(copy).SequenceEqual(Hash(bigFile))
                        && File.ReadAllText(Path.Combine(root, "sub", "leia.txt")) == "oferecida" && Directory.Exists(Path.Combine(root, "sub", "vazia"));
            check("o Ctrl+V traz os 1,5 GB de lá direto para a pasta, iguais, mesmo com a conexão caindo no meio", same && cut,
                $"{problem ?? "colou"}, conexão derrubada: {cut}, {watch.Elapsed.TotalSeconds:0.0} s, sem cópia temporária: {Copies() == 0}");
            check("o andamento da colagem chega a 100 %, sem erro", files.Delivered == files.TotalBytes && files.Error is null,
                $"{FileReceiver.Size(files.Delivered)} de {FileReceiver.Size(files.TotalBytes)}{(files.Error is null ? "" : ", " + files.Error)}");

            // Um arquivo que sumiu lá depois de copiado: o motivo vem de lá e fica como erro da colagem, com o nome dele.
            File.Delete(Path.Combine(folder, "sub", "leia.txt"));
            int index = files.Items.ToList().FindIndex(i => i.Path.EndsWith("leia.txt"));
            var format = new FORMATETC { cfFormat = unchecked((short)RegisterClipboardFormat("FileContents")), dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = index, tymed = TYMED.TYMED_ISTREAM };
            files.GetData(ref format, out var medium);
            var stream = (IStream)Marshal.GetObjectForIUnknown(medium.unionmember);
            Marshal.Release(medium.unionmember);
            bool failed = false;
            try { stream.Read(new byte[100], 100, IntPtr.Zero); }
            catch (COMException) { failed = true; }
            check("arquivo que não dá para ler lá vira erro da colagem, com o nome e o motivo", failed && files.Error?.StartsWith("leia.txt:") == true, files.Error ?? "sem erro");
        }
        finally
        {
            session.ClipboardReceived -= OnClipboard;
            File.Delete(bigFile);
            if (Directory.Exists(target)) Directory.Delete(target, true);
        }
    }

    /// <summary>
    /// Cola os arquivos na pasta como o Ctrl+V do Explorer e espera o Windows terminar; o texto do problema, ou null.
    /// </summary>
    private static async Task<string?> PasteAsync(VirtualFiles files, string folder, int seconds = 120)
    {
        byte[] packet = MarshalOnClipboardThread(files);
        string? problem = null;
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                problem = Drop(packet, folder);
                // O Windows pode copiar em segundo plano: esta linha fica viva (e atendendo mensagens) até ele acabar.
                var until = DateTime.UtcNow.AddSeconds(seconds);
                while (problem is null && DateTime.UtcNow < until && !(files.Delivered >= files.TotalBytes && AllClosed(folder)))
                {
                    Application.DoEvents();
                    Thread.Sleep(50);
                }
                if (problem is null && files.Delivered < files.TotalBytes) problem = files.Error ?? $"parou em {files.Delivered} de {files.TotalBytes} bytes";
            }
            catch (Exception ex) { problem = $"{ex.GetType().Name}: {ex.Message}"; }
            finished.TrySetResult();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await finished.Task;
        return problem;
    }

    // Todos os arquivos colados já foram fechados pelo Windows.
    private static bool AllClosed(string folder)
    {
        try
        {
            foreach (string file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
                using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None)) { }
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static byte[] MarshalOnClipboardThread(VirtualFiles files)
    {
        byte[] packet = [];
        Exception? failure = null;
        VirtualClipboard.Context.Send(_ =>
        {
            try
            {
                Check(CreateStreamOnHGlobal(IntPtr.Zero, true, out IStream stream));
                IntPtr unknown = Marshal.GetIUnknownForObject(files);
                Guid iid = typeof(ComDataObject).GUID;
                try { Check(CoMarshalInterface(stream, ref iid, unknown, 0 /* MSHCTX_LOCAL */, IntPtr.Zero, 0)); }
                finally { Marshal.Release(unknown); }
                stream.Stat(out STATSTG stat, 1);
                stream.Seek(0, 0, IntPtr.Zero);
                packet = new byte[stat.cbSize];
                stream.Read(packet, packet.Length, IntPtr.Zero);
            }
            catch (Exception ex) { failure = ex; }
        }, null);
        if (failure is not null) throw failure;
        return packet;
    }

    private static string? Drop(byte[] packet, string folder)
    {
        OleInitialize(IntPtr.Zero);
        Check(CreateStreamOnHGlobal(IntPtr.Zero, true, out IStream stream));
        stream.Write(packet, packet.Length, IntPtr.Zero);
        stream.Seek(0, 0, IntPtr.Zero);
        Guid iid = typeof(ComDataObject).GUID;
        Check(CoUnmarshalInterface(stream, ref iid, out object unmarshaled));
        var data = (ComDataObject)unmarshaled;

        Guid shellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe"), uiObject = new("3981e225-f559-11d3-8e3a-00c04f6837d5"), dropTarget = new("00000122-0000-0000-C000-000000000046");
        int hr = SHCreateItemFromParsingName(Path.GetFullPath(folder), IntPtr.Zero, ref shellItem, out IShellItem item);
        if (hr < 0) return $"a pasta não abriu no Windows (0x{hr:X8})";
        hr = item.BindToHandler(IntPtr.Zero, ref uiObject, ref dropTarget, out IntPtr pointer);
        if (hr < 0) return $"a pasta não aceita soltar (0x{hr:X8})";
        var target = (IDropTarget)Marshal.GetObjectForIUnknown(pointer);
        Marshal.Release(pointer);
        int effect = 1; // DROPEFFECT_COPY
        hr = target.DragEnter(data, 0, 0, ref effect);
        if (hr < 0 || (effect & 1) == 0) return $"o Windows não aceitou a cópia nesta pasta (0x{hr:X8}, efeito {effect})";
        effect = 1;
        hr = target.Drop(data, 0, 0, ref effect);
        return hr < 0 ? $"o Windows recusou a colagem (0x{hr:X8})" : null;
    }

    private static void Check(int hr)
    {
        if (hr < 0) Marshal.ThrowExceptionForHR(hr);
    }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        [PreserveSig] int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
    }

    [ComImport, Guid("00000122-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDropTarget
    {
        [PreserveSig] int DragEnter(ComDataObject data, int keyState, long point, ref int effect);
        [PreserveSig] int DragOver(int keyState, long point, ref int effect);
        [PreserveSig] int DragLeave();
        [PreserveSig] int Drop(ComDataObject data, int keyState, long point, ref int effect);
    }

    [DllImport("ole32.dll")] private static extern int OleInitialize(IntPtr reserved);
    [DllImport("ole32.dll")] private static extern int CreateStreamOnHGlobal(IntPtr global, bool deleteOnRelease, out IStream stream);
    [DllImport("ole32.dll")] private static extern int CoMarshalInterface(IStream stream, ref Guid iid, IntPtr unknown, uint destContext, IntPtr destContextPointer, uint flags);
    [DllImport("ole32.dll")] private static extern int CoUnmarshalInterface(IStream stream, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object unknown);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHCreateItemFromParsingName(string path, IntPtr bindContext, ref Guid iid, out IShellItem item);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormat(string name);
}
