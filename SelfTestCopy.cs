using System.Diagnostics;
using System.Security.Cryptography;

namespace Ponte;

// 1.21.0: cópia de pasta grande de lá (controlado) para cá (visualizador). Passa do limite antigo de 1 GB, mostra o
// andamento, para quando outra coisa é copiada lá, e é recusada sem derrubar a sessão quando falta espaço aqui.
internal static partial class SelfTest
{
    private static async Task CheckBigCopyAsync(HostService host, ViewerSession session, string dir, Checker check)
    {
        var there = host.Current!;
        // 1,1 GB: 1 MB sorteado no começo e o resto vazio. O NTFS não grava os zeros, então criar é na hora.
        string folder = Path.Combine(dir, "pasta grande");
        Directory.CreateDirectory(Path.Combine(folder, "sub"));
        string bigFile = Path.Combine(folder, "sub", "grande-autoteste.bin");
        const long size = (1L << 30) + (100L << 20);
        await using (var f = new FileStream(bigFile, FileMode.Create, FileAccess.Write))
        {
            f.Write(RandomNumberGenerator.GetBytes(1 << 20));
            f.SetLength(size);
        }
        File.WriteAllText(Path.Combine(folder, "leia.txt"), "pasta grande");
        string copies = Path.Combine(Path.GetTempPath(), "Ponte", "Copiado");
        int Leftovers() => Directory.Exists(copies) ? Directory.EnumerateFiles(copies, "grande-autoteste.bin", SearchOption.AllDirectories).Count() : 0;

        check("pasta de 1,1 GB passa do limite antigo e cabe no novo",
            ClipboardSender.Expand([folder], big: false) is null && ClipboardSender.Expand([folder]) is { Count: 2 });

        var statuses = new List<string>();
        var progressed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var interrupted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refused = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrived = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnStatus(string text)
        {
            lock (statuses) statuses.Add(text);
            if (text.StartsWith("Recebendo")) progressed.TrySetResult();
            if (text.Contains("interrompida")) interrupted.TrySetResult();
            if (text.StartsWith("Não deu")) refused.TrySetResult(text);
        }
        void OnClipboard(ClipboardContent content)
        {
            if (content.Files is { } list) arrived.TrySetResult(list);
        }
        session.CopyStatus += OnStatus;
        session.ClipboardReceived += OnClipboard;
        try
        {
            // 1. Copiar outra coisa lá no meio da cópia grande: ela para, e o que tinha chegado sai do disco daqui.
            var first = there.SendClipboardAsync(new(Files: [folder]));
            bool started = await Task.WhenAny(progressed.Task, Task.Delay(20000)) == progressed.Task;
            await there.SendClipboardAsync(new(Text: "Ponte: outra coisa copiada"));
            bool stopped = await Task.WhenAny(interrupted.Task, Task.Delay(20000)) == interrupted.Task;
            await Task.WhenAny(first, Task.Delay(20000));
            bool cleaned = await WaitAsync(() => Leftovers() == 0);
            check("copiar outra coisa lá interrompe a cópia grande que vinha, e o pedaço que chegou é apagado",
                started && stopped && first.IsCompletedSuccessfully && !arrived.Task.IsCompleted && cleaned,
                $"andamento {started}, interrompida {stopped}, envio terminou {first.IsCompleted}, sobras {Leftovers()}");

            // 2. A cópia inteira: chega igual, com o andamento na barra e o aviso de que o Ctrl+V está pronto.
            lock (statuses) statuses.Clear();
            var watch = Stopwatch.StartNew();
            await there.SendClipboardAsync(new(Files: [folder]));
            string[]? list = await Task.WhenAny(arrived.Task, Task.Delay(180000)) == arrived.Task ? arrived.Task.Result : null;
            watch.Stop();
            string top = list?.FirstOrDefault(p => Path.GetFileName(p) == "pasta grande") ?? "";
            string copy = Path.Combine(top, "sub", "grande-autoteste.bin");
            bool same = list?.Length == 1 && File.Exists(copy) && new FileInfo(copy).Length == size && Hash(copy).SequenceEqual(Hash(bigFile))
                        && File.ReadAllText(Path.Combine(top, "leia.txt")) == "pasta grande";
            check("pasta de 1,1 GB copiada lá chega inteira aqui", same,
                list is null ? "não chegou" : $"{watch.Elapsed.TotalSeconds:0.0} s, {size / watch.Elapsed.TotalSeconds / (1 << 20):0} MB/s");
            string[] seen;
            lock (statuses) seen = [.. statuses];
            check("a barra mostra o andamento da cópia e avisa quando o Ctrl+V está pronto",
                seen.Any(s => s.StartsWith("Recebendo a cópia de lá") && s.Contains(" de ") && s.Contains('%')) && seen.LastOrDefault()?.Contains("cole com Ctrl+V") == true,
                string.Join(" | ", seen.Take(2).Concat(seen.TakeLast(1))));
            if (top.Length > 0) Directory.Delete(Path.GetDirectoryName(top)!, true);

            // 3. Sem espaço aqui: a cópia é recusada na hora, lá fica sabendo, e a sessão segue (um arquivo enviado depois chega).
            arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
            string small = Path.Combine(dir, "copiado");
            FileReceiver.Reserve = long.MaxValue / 4;
            string why;
            try
            {
                await there.SendClipboardAsync(new(Files: [small]));
                why = await Task.WhenAny(refused.Task, Task.Delay(10000)) == refused.Task ? refused.Task.Result : "não recusou";
            }
            finally { FileReceiver.Reserve = 512L << 20; }
            bool told = await WaitAsync(() => Log().Contains("não recebeu a cópia de arquivos"));
            var after = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnFile(string path) => after.TrySetResult(path);
            session.FileReceived += OnFile;
            string loose = Path.Combine(dir, "solto.txt");
            await there.SendFileAsync(loose, null);
            string? next = await Task.WhenAny(after.Task, Task.Delay(10000)) == after.Task ? after.Task.Result : null;
            session.FileReceived -= OnFile;
            check("sem espaço aqui, a cópia é recusada, lá fica sabendo e a sessão segue",
                why.Contains("falta espaço") && told && !arrived.Task.IsCompleted && next is not null && File.ReadAllText(next) == "arquivo solto",
                $"{why} | lá avisado: {told} | arquivo depois: {next ?? "não chegou"}");

            // 4. Com a área de transferência compartilhada desligada aqui, a cópia de arquivos nem vem.
            session.AcceptsCopies = false;
            try
            {
                await there.SendClipboardAsync(new(Files: [small]));
                bool off = await WaitAsync(() => Log().Contains("desligada"));
                check("com a área de transferência desligada aqui, a cópia de arquivos de lá é recusada", off && !arrived.Task.IsCompleted);
            }
            finally { session.AcceptsCopies = true; }
        }
        finally
        {
            session.CopyStatus -= OnStatus;
            session.ClipboardReceived -= OnClipboard;
            File.Delete(bigFile);
        }
    }

    private static byte[] Hash(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        return SHA256.HashData(stream);
    }

    private static string Log()
    {
        try { return File.ReadAllText(SessionLog.FilePath); }
        catch (IOException) { return ""; }
    }
}
