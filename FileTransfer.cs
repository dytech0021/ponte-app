using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Ponte;

/// <summary>Grava os arquivos que chegam numa pasta fixa. Nada do que chega é aberto nem executado.</summary>
internal sealed class FileReceiver(string directory) : IDisposable
{
    /// <summary>Maior arquivo aceito; numa cópia (1.21.0), também o maior total dela.</summary>
    public const long MaxSize = 10L << 30;
    public const int MaxClipboardFiles = 100_000;
    /// <summary>Espaço que precisa sobrar no disco depois de receber uma cópia. O autoteste o aumenta para simular o disco cheio.</summary>
    internal static long Reserve = 512L << 20;

    private FileStream? _file;
    private string _path = "";
    private long _remaining;
    // Arquivos copiados (1.19.0): vão para uma pasta temporária, com as subpastas, e no fim para a área de transferência.
    private string _batchDir = "";
    private int _batchLeft;
    private readonly List<string> _batchTop = [];
    private readonly HashSet<string> _batchTopSet = new(StringComparer.OrdinalIgnoreCase);
    // 1.21.0: o total anunciado e o que já chegou, para o andamento. Uma cópia recusada aqui continua chegando até quem
    // manda saber da recusa: o resto dela só é contado (_discarding), para não cair na pasta dos arquivos recebidos.
    private long _batchBytes, _batchReceived, _lastReport;
    private bool _discarding, _reported;

    // As cópias ainda chegando, de todas as sessões: a limpeza das antigas não mexe nelas.
    private static readonly HashSet<string> s_receiving = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Os arquivos e pastas copiados lá chegaram todos: o primeiro nível deles, para pôr na área de transferência.</summary>
    public event Action<string[]>? ClipboardFilesReady;
    /// <summary>Como vai a cópia de arquivos que está chegando (1.21.0), para a barra de status: andamento, pronta, interrompida, recusada.</summary>
    public event Action<string>? ClipboardStatus;
    /// <summary>Andamento numérico da mesma cópia, para a barra de progresso: recebidos e total (0 e 0 quando ela acaba, de um jeito ou de outro).</summary>
    public event Action<long, long>? ClipboardProgress;
    /// <summary>A cópia que está chegando foi recusada aqui (falta espaço, erro ao gravar): o motivo, para avisar quem manda.</summary>
    public event Action<string>? ClipboardRefused;
    /// <summary>Falso quando quem usa desligou a área de transferência compartilhada: as cópias de arquivos são recusadas logo.</summary>
    public Func<bool>? AcceptsCopies;

    /// <summary>Trata as mensagens de arquivo; devolve o caminho quando um arquivo termina de chegar.</summary>
    public string? Handle(Msg type, byte[] payload)
    {
        if (_discarding && type is Msg.FileStart or Msg.FileChunk or Msg.FileEnd)
        {
            if (type == Msg.FileEnd && --_batchLeft <= 0) EndBatch();
            return null;
        }
        switch (type)
        {
            case Msg.ClipboardFiles:
                // Uma cópia nova substitui a que ainda estava chegando.
                DropFile();
                EndBatch(deleteFiles: true);
                var batch = Channel.FromJson<ClipboardFilesMsg>(payload);
                if (batch.Count is < 1 or > MaxClipboardFiles) return null;
                _batchLeft = batch.Count;
                _batchBytes = Math.Max(0, batch.Bytes);
                _lastReport = Stopwatch.GetTimestamp();
                if (AcceptsCopies?.Invoke() == false)
                {
                    Refuse("a área de transferência compartilhada está desligada nele", quiet: true);
                    return null;
                }
                try
                {
                    _batchDir = NewClipboardDir();
                    if (_batchBytes > 0 && FreeSpace(_batchDir) is { } free && free - _batchBytes < Reserve)
                        Refuse($"falta espaço no disco {Path.GetPathRoot(_batchDir)?.TrimEnd('\\')} (a cópia tem {Size(_batchBytes)} e há {Size(Math.Max(0, free))} livres)");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Refuse("não foi possível criar a pasta da cópia (" + ex.Message + ")");
                }
                return null;

            case Msg.ClipboardFilesStop:
                // Quem manda parou a cópia no meio (copiaram outra coisa lá, ou um arquivo deixou de ser lido): o que chegou sai.
                bool shown = _batchLeft > 0 && !_discarding && _reported;
                DropFile();
                EndBatch(deleteFiles: true);
                if (shown) ClipboardStatus?.Invoke("A cópia que vinha de lá foi interrompida: copiaram outra coisa lá, ou um arquivo não pôde ser lido.");
                return null;

            case Msg.FileStart:
                if (_file is not null)
                {
                    // Começou outro sem o anterior terminar: o anterior, e a cópia de que ele fazia parte, ficam sem efeito.
                    DropFile();
                    EndBatch(deleteFiles: true);
                }
                var start = Channel.FromJson<FileStartMsg>(payload);
                if (start.Size < 0 || start.Size > MaxSize) throw new InvalidDataException("Tamanho de arquivo inválido.");
                if (_batchLeft > 0)
                {
                    string relative = SafeRelative(start.Name);
                    try
                    {
                        _path = UniquePath(_batchDir, relative);
                        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                        _file = Create(_path);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Refuse($"não foi possível gravar {relative} ({ex.Message})");
                        return null;
                    }
                    string top = Path.Combine(_batchDir, Path.GetRelativePath(_batchDir, _path).Split(Path.DirectorySeparatorChar)[0]);
                    if (_batchTopSet.Add(top)) _batchTop.Add(top);
                }
                else
                {
                    Directory.CreateDirectory(directory);
                    _path = UniquePath(directory, SafeName(start.Name));
                    _file = Create(_path);
                }
                _remaining = start.Size;
                return null;

            case Msg.FileChunk when _file is not null:
                if (payload.Length > _remaining)
                {
                    DropFile();
                    EndBatch(deleteFiles: true);
                    throw new InvalidDataException("Arquivo maior que o anunciado.");
                }
                try { _file.Write(payload); }
                catch (IOException ex) when (_batchLeft > 0)
                {
                    // Disco cheio no meio da cópia: ela é recusada, e a sessão continua.
                    Refuse("não foi possível gravar (" + ex.Message + ")");
                    return null;
                }
                _remaining -= payload.Length;
                if (_batchLeft > 0)
                {
                    _batchReceived += payload.Length;
                    Report();
                }
                return null;

            case Msg.FileEnd when _file is not null:
                if (_remaining != 0)
                {
                    DropFile();
                    // Numa cópia, um arquivo incompleto a deixa toda sem efeito; o resto dela só é contado.
                    if (_batchLeft > 0)
                    {
                        Refuse("um arquivo chegou incompleto");
                        if (--_batchLeft <= 0) EndBatch();
                    }
                    return null;
                }
                _file.Dispose();
                _file = null;
                if (_batchLeft == 0) return _path;
                if (--_batchLeft == 0) FinishBatch();
                else Report();
                return null;
        }
        return null;
    }

    // Sem o buffer do FileStream: cada pedaço vai direto ao disco, e um disco cheio aparece na escrita, não ao fechar.
    private static FileStream Create(string path) => new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 0);

    private void Report()
    {
        long now = Stopwatch.GetTimestamp();
        if (Stopwatch.GetElapsedTime(_lastReport, now).TotalMilliseconds < 500) return;
        _lastReport = now;
        _reported = true;
        ClipboardProgress?.Invoke(_batchReceived, _batchBytes);
        ClipboardStatus?.Invoke(_batchBytes > 0
            ? $"Recebendo a cópia de lá: {Size(_batchReceived)} de {Size(_batchBytes)} ({Math.Min(100, _batchReceived * 100 / _batchBytes)} %). O Ctrl+V fica pronto quando terminar."
            : $"Recebendo a cópia de lá: {Size(_batchReceived)} até agora, faltam {_batchLeft} arquivos. O Ctrl+V fica pronto quando terminar.");
    }

    private void FinishBatch()
    {
        string[] top = [.. _batchTop];
        string dir = _batchDir;
        bool reported = _reported;
        long bytes = _batchReceived;
        EndBatch();
        if (reported) ClipboardStatus?.Invoke($"A cópia de lá chegou ({Size(bytes)}): cole com Ctrl+V.");
        ClipboardFilesReady?.Invoke(top);
        // A área de transferência agora aponta para esta: as anteriores com mais de meia hora (um Ctrl+V delas já acabou) saem.
        CleanCopies(TimeSpan.FromMinutes(30), keep: dir);
    }

    // Fim da cópia que estava chegando, inteira ou não; deleteFiles apaga o que dela já estava no disco.
    private void EndBatch(bool deleteFiles = false)
    {
        if (_batchDir.Length > 0)
        {
            lock (s_receiving) s_receiving.Remove(_batchDir);
            if (deleteFiles) DeleteLater(_batchDir);
        }
        _batchDir = "";
        _batchLeft = 0;
        _batchTop.Clear();
        _batchTopSet.Clear();
        if (_reported) ClipboardProgress?.Invoke(0, 0);
        _batchBytes = _batchReceived = 0;
        _discarding = _reported = false;
    }

    // Recusa a cópia que está chegando: o que chegou dela sai, o resto só é contado até acabar, e quem manda fica sabendo.
    private void Refuse(string reason, bool quiet = false)
    {
        DropFile();
        if (_batchDir.Length > 0)
        {
            lock (s_receiving) s_receiving.Remove(_batchDir);
            DeleteLater(_batchDir);
            _batchDir = "";
        }
        _discarding = true;
        if (_reported) ClipboardProgress?.Invoke(0, 0);
        _reported = false;
        if (!quiet) ClipboardStatus?.Invoke($"Não deu para receber a cópia de lá: {reason}.");
        ClipboardRefused?.Invoke(reason);
    }

    // O arquivo que estava chegando fica pela metade: sai do disco.
    private void DropFile()
    {
        if (_file is null) return;
        _file.Dispose();
        _file = null;
        try { File.Delete(_path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // O caminho relativo vem do outro computador: cada parte passa pelo mesmo filtro do nome, sem "..".
    private static string SafeRelative(string name)
    {
        var parts = name.Replace('\\', '/').Split('/').Where(p => p.Length > 0 && p != "." && p != "..").Take(32).Select(SafeName).ToArray();
        return parts.Length == 0 ? "arquivo" : Path.Combine(parts);
    }

    private static string CopiesRoot => Path.Combine(Path.GetTempPath(), "Ponte", "Copiado");

    // Uma pasta nova por cópia, em %TEMP%\Ponte\Copiado; as de mais de um dia são apagadas.
    private static string NewClipboardDir()
    {
        CleanCopies(TimeSpan.FromDays(1), keep: "");
        string dir = Path.Combine(CopiesRoot, DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"));
        Directory.CreateDirectory(dir);
        lock (s_receiving) s_receiving.Add(dir);
        return dir;
    }

    // Apaga as cópias recebidas mais velhas que o prazo, fora a indicada e as que ainda estão chegando. Fica em segundo
    // plano: apagar 10 GB não pode segurar a sessão, que recebe a tela pelo mesmo caminho.
    private static void CleanCopies(TimeSpan age, string keep) => Task.Run(() =>
    {
        try
        {
            foreach (var old in new DirectoryInfo(CopiesRoot).EnumerateDirectories())
            {
                if (DateTime.UtcNow - old.CreationTimeUtc <= age || string.Equals(old.FullName, keep, StringComparison.OrdinalIgnoreCase)) continue;
                lock (s_receiving) if (s_receiving.Contains(old.FullName)) continue;
                Delete(old.FullName);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    });

    private static void DeleteLater(string dir) => Task.Run(() => Delete(dir));

    private static void Delete(string dir)
    {
        try { Directory.Delete(dir, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static long? FreeSpace(string path)
    {
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace; }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>"850 KB", "120 MB", "8,4 GB".</summary>
    internal static string Size(long bytes) => bytes >= 1L << 30
        ? (bytes / (double)(1L << 30)).ToString("0.0", CultureInfo.GetCultureInfo("pt-BR")) + " GB"
        : bytes >= 1L << 20 ? $"{bytes >> 20} MB" : $"{(bytes + 1023) >> 10} KB";

    // O nome vem do outro computador: fica só o último componente, sem caracteres ou nomes reservados.
    internal static string SafeName(string name)
    {
        string n = name.Replace('\\', '/').Split('/').Last();
        foreach (char c in Path.GetInvalidFileNameChars()) n = n.Replace(c, '_');
        n = n.Trim().TrimEnd('.');
        if (n.Length > 150) n = n[..150];
        string stem = Path.GetFileNameWithoutExtension(n).ToUpperInvariant();
        string[] reserved = { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "LPT1", "LPT2", "LPT3" };
        return n.Length == 0 || reserved.Contains(stem) ? "arquivo_" + n : n;
    }

    private static string UniquePath(string dir, string name)
    {
        string path = Path.Combine(dir, name);
        for (int i = 1; File.Exists(path); i++)
            path = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(name)} ({i}){Path.GetExtension(name)}");
        return path;
    }

    /// <summary>A sessão acabou: um arquivo ou uma cópia pela metade sai do disco.</summary>
    public void Dispose()
    {
        bool receiving = _batchLeft > 0 && !_discarding;
        DropFile();
        EndBatch(deleteFiles: true);
        if (receiving) ClipboardStatus?.Invoke("A cópia que vinha de lá parou porque a conexão caiu. Quando voltar, copie de novo lá.");
    }
}

/// <summary>O que foi copiado num dos lados: texto, imagem (PNG) ou arquivos e pastas (caminhos neste computador).</summary>
/// <summary>Virtual (1.22.0) é uma cópia grande de lá, oferecida: vai para a área de transferência sem estar no disco.</summary>
internal sealed record ClipboardContent(string? Text = null, byte[]? Png = null, string[]? Files = null, VirtualFiles? Virtual = null);

internal static class ClipboardSender
{
    public const int MaxImage = 32 << 20;
    /// <summary>Limites de uma cópia de arquivos até a 1.20: um Ponte assim do outro lado continua recebendo só isso.</summary>
    public const long OldMaxBytes = 1L << 30;
    public const int OldMaxFiles = 5000;

    /// <summary>
    /// Manda o que foi copiado. Imagem e arquivos só vão para um Ponte 1.19.0 em diante (<see cref="Caps.ClipboardPlus"/>);
    /// para um anterior, só o texto. Os arquivos vão logo, para o Ctrl+V de lá ser na hora: até 10 GB e 100.000 de uma vez
    /// para um Ponte 1.21.0 em diante (<paramref name="big"/>, <see cref="Caps.BigClipboard"/>), 1 GB e 5.000 para um anterior.
    /// </summary>
    public static async Task SendAsync(Channel channel, ClipboardContent c, bool plus, bool big, CancellationToken ct)
    {
        // 1.21.0: o que foi copiado agora substitui a cópia de arquivos que ainda estava indo; senão ela chegaria depois, por cima.
        if (big) channel.StopOutgoingCopy();
        if (c.Text is { Length: > 0 } text) await channel.SendAsync(Msg.Clipboard, Encoding.UTF8.GetBytes(text), ct);
        else if (!plus) return;
        else if (c.Png is { Length: > 0 and <= MaxImage } png) await channel.SendAsync(Msg.ClipboardImage, png, ct);
        else if (c.Files is { Length: > 0 } roots && await Task.Run(() => Expand(roots, big), ct) is { Count: > 0 } files) await FileSender.SendClipboardAsync(channel, files, big, ct);
    }

    /// <summary>
    /// Os arquivos de uma cópia do Explorer, com o caminho a partir do que foi copiado e o tamanho; null se passar dos
    /// limites (os da 1.21.0 em diante com <paramref name="big"/>, os anteriores sem).
    /// </summary>
    public static List<(string Path, string Relative, long Size)>? Expand(string[] roots, bool big = true) =>
        Expand(roots, big ? FileReceiver.MaxSize : OldMaxBytes, big ? FileReceiver.MaxClipboardFiles : OldMaxFiles);

    public static List<(string Path, string Relative, long Size)>? Expand(string[] roots, long maxBytes, int maxFiles)
    {
        var files = new List<(string, string, long)>();
        long total = 0;
        foreach (string root in roots)
        {
            string parent = Path.GetDirectoryName(root.TrimEnd('\\')) ?? "";
            IEnumerable<string> found;
            try { found = Directory.Exists(root) ? Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories) : File.Exists(root) ? [root] : []; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (string path in found)
            {
                long size;
                try { size = new FileInfo(path).Length; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                total += size;
                if (total > maxBytes || files.Count >= maxFiles) return null;
                files.Add((path, Path.GetRelativePath(parent, path).Replace('\\', '/'), size));
            }
        }
        return files;
    }
}

internal static class FileSender
{
    public static async Task SendAsync(Channel channel, string path, IProgress<int>? progress, CancellationToken ct)
    {
        await channel.FileLock.WaitAsync(ct);
        try
        {
            await using var file = Open(path);
            await SendFileAsync(channel, file, Path.GetFileName(path), new byte[64 * 1024], progress, ct, CancellationToken.None);
        }
        finally { channel.FileLock.Release(); }
    }

    /// <summary>
    /// Arquivos copiados (1.19.0): o anúncio e os arquivos, com o caminho relativo, sem outro envio no meio.
    /// Um arquivo que não abre aqui (em uso, sem permissão) vai vazio, para a contagem do outro lado fechar.
    /// Com <paramref name="big"/> (1.21.0), o anúncio leva o total, e a cópia pode parar no meio: uma cópia nova, a recusa
    /// de lá (sem espaço) ou um erro de leitura aqui a interrompem, e quem recebe descarta o que chegou.
    /// </summary>
    public static async Task SendClipboardAsync(Channel channel, IReadOnlyList<(string Path, string Relative, long Size)> files, bool big, CancellationToken ct)
    {
        using var copy = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (big) channel.StartOutgoingCopy(copy);
        try
        {
            await channel.FileLock.WaitAsync(copy.Token);
            try
            {
                await channel.SendJsonAsync(Msg.ClipboardFiles, new ClipboardFilesMsg(files.Count, files.Sum(f => f.Size)), ct);
                var buffer = new byte[64 * 1024];
                try
                {
                    foreach (var (path, relative, _) in files)
                    {
                        copy.Token.ThrowIfCancellationRequested();
                        FileStream? file;
                        try { file = Open(path); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { file = null; }
                        if (file is null)
                        {
                            await channel.SendJsonAsync(Msg.FileStart, new FileStartMsg(relative, 0), ct);
                            await channel.SendAsync(Msg.FileEnd, default, ct);
                            continue;
                        }
                        await using (file) await SendFileAsync(channel, file, relative, buffer, null, ct, copy.Token);
                    }
                }
                catch (Exception ex) when (big && !ct.IsCancellationRequested && ex is OperationCanceledException or IOException or UnauthorizedAccessException)
                {
                    // Parou no meio. Se foi a conexão que caiu, este aviso também falha, e quem chamou fica sabendo.
                    await channel.SendAsync(Msg.ClipboardFilesStop, default, ct);
                }
            }
            finally { channel.FileLock.Release(); }
        }
        finally
        {
            if (big) channel.EndOutgoingCopy(copy);
        }
    }

    // Sem o buffer do FileStream: a leitura já é em pedaços de 64 KB, e uma cópia de 100.000 arquivos não aloca um buffer por arquivo.
    private static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 0, useAsync: true);

    // stop só interrompe entre um pedaço e outro: cancelar uma escrita no meio da mensagem desalinharia o canal.
    // Nunca vai mais que o tamanho anunciado, nem se o arquivo crescer enquanto isso.
    private static async Task SendFileAsync(Channel channel, FileStream file, string name, byte[] buffer, IProgress<int>? progress, CancellationToken ct, CancellationToken stop)
    {
        long length = file.Length, sent = 0;
        await channel.SendJsonAsync(Msg.FileStart, new FileStartMsg(name, length), ct);
        int n;
        while (sent < length && (n = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, length - sent)), stop)) > 0)
        {
            await channel.SendAsync(Msg.FileChunk, buffer.AsMemory(0, n), ct);
            sent += n;
            progress?.Report(length == 0 ? 100 : (int)(sent * 100 / length));
        }
        await channel.SendAsync(Msg.FileEnd, default, ct);
    }
}
