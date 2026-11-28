using System.Text;

namespace Ponte;

/// <summary>Grava os arquivos que chegam numa pasta fixa. Nada do que chega é aberto nem executado.</summary>
internal sealed class FileReceiver(string directory) : IDisposable
{
    public const long MaxSize = 8L << 30;
    public const int MaxClipboardFiles = 5000;

    private FileStream? _file;
    private string _path = "";
    private long _remaining;
    // Arquivos copiados (1.19.0): vão para uma pasta temporária, com as subpastas, e no fim para a área de transferência.
    private string _batchDir = "";
    private int _batchLeft;
    private readonly List<string> _batchTop = [];

    /// <summary>Os arquivos e pastas copiados lá chegaram todos: o primeiro nível deles, para pôr na área de transferência.</summary>
    public event Action<string[]>? ClipboardFilesReady;

    /// <summary>Trata as mensagens de arquivo; devolve o caminho quando um arquivo termina de chegar.</summary>
    public string? Handle(Msg type, byte[] payload)
    {
        switch (type)
        {
            case Msg.ClipboardFiles:
                Abort();
                var batch = Channel.FromJson<ClipboardFilesMsg>(payload);
                if (batch.Count is < 1 or > MaxClipboardFiles) return null;
                _batchDir = NewClipboardDir();
                _batchLeft = batch.Count;
                _batchTop.Clear();
                return null;

            case Msg.FileStart:
                Abort();
                var start = Channel.FromJson<FileStartMsg>(payload);
                if (start.Size < 0 || start.Size > MaxSize) throw new InvalidDataException("Tamanho de arquivo inválido.");
                if (_batchLeft > 0)
                {
                    string relative = SafeRelative(start.Name);
                    _path = UniquePath(_batchDir, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                    string top = Path.Combine(_batchDir, relative.Split(Path.DirectorySeparatorChar)[0]);
                    if (!_batchTop.Contains(top)) _batchTop.Add(top);
                }
                else
                {
                    Directory.CreateDirectory(directory);
                    _path = UniquePath(directory, SafeName(start.Name));
                }
                _file = new FileStream(_path, FileMode.CreateNew, FileAccess.Write);
                _remaining = start.Size;
                return null;

            case Msg.FileChunk when _file is not null:
                if (payload.Length > _remaining)
                {
                    Abort();
                    throw new InvalidDataException("Arquivo maior que o anunciado.");
                }
                _file.Write(payload);
                _remaining -= payload.Length;
                return null;

            case Msg.FileEnd when _file is not null:
                if (_remaining != 0)
                {
                    Abort();
                    return null;
                }
                _file.Dispose();
                _file = null;
                if (_batchLeft == 0) return _path;
                if (--_batchLeft == 0) ClipboardFilesReady?.Invoke([.. _batchTop]);
                return null;
        }
        return null;
    }

    // O caminho relativo vem do outro computador: cada parte passa pelo mesmo filtro do nome, sem "..".
    private static string SafeRelative(string name)
    {
        var parts = name.Replace('\\', '/').Split('/').Where(p => p.Length > 0 && p != "." && p != "..").Take(32).Select(SafeName).ToArray();
        return parts.Length == 0 ? "arquivo" : Path.Combine(parts);
    }

    // Uma pasta nova por cópia, em %TEMP%\Ponte\Copiado; as de mais de um dia são apagadas aqui.
    private static string NewClipboardDir()
    {
        string root = Path.Combine(Path.GetTempPath(), "Ponte", "Copiado");
        try
        {
            foreach (var old in new DirectoryInfo(root).EnumerateDirectories())
                if (DateTime.UtcNow - old.CreationTimeUtc > TimeSpan.FromDays(1)) old.Delete(true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        string dir = Path.Combine(root, DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    // O nome vem do outro computador: fica só o último componente, sem caracteres ou nomes reservados.
    private static string SafeName(string name)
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

    private void Abort()
    {
        if (_file is null) return;
        // Um arquivo copiado que falhou no meio desfaz a cópia inteira: a área de transferência não fica com a metade.
        _batchLeft = 0;
        _file.Dispose();
        _file = null;
        try { File.Delete(_path); }
        catch (IOException) { }
    }

    public void Dispose() => Abort();
}

/// <summary>O que foi copiado num dos lados: texto, imagem (PNG) ou arquivos e pastas (caminhos neste computador).</summary>
internal sealed record ClipboardContent(string? Text = null, byte[]? Png = null, string[]? Files = null);

internal static class ClipboardSender
{
    public const int MaxImage = 32 << 20;
    public const long MaxFilesBytes = 1L << 30;

    /// <summary>
    /// Manda o que foi copiado. Imagem e arquivos só vão para um Ponte 1.19.0 em diante (<see cref="Caps.ClipboardPlus"/>);
    /// para um anterior, só o texto. Os arquivos (até 1 GB e 5.000 de uma vez) vão logo, para o Ctrl+V de lá ser na hora.
    /// </summary>
    public static async Task SendAsync(Channel channel, ClipboardContent c, bool plus, CancellationToken ct)
    {
        if (c.Text is { Length: > 0 } text) await channel.SendAsync(Msg.Clipboard, Encoding.UTF8.GetBytes(text), ct);
        else if (!plus) return;
        else if (c.Png is { Length: > 0 and <= MaxImage } png) await channel.SendAsync(Msg.ClipboardImage, png, ct);
        else if (c.Files is { Length: > 0 } roots && await Task.Run(() => Expand(roots), ct) is { Count: > 0 } files) await FileSender.SendClipboardAsync(channel, files, ct);
    }

    /// <summary>Os arquivos de uma cópia do Explorer, com o caminho a partir do que foi copiado; null se passar dos limites.</summary>
    public static List<(string Path, string Relative)>? Expand(string[] roots)
    {
        var files = new List<(string, string)>();
        long total = 0;
        foreach (string root in roots)
        {
            string parent = Path.GetDirectoryName(root.TrimEnd('\\')) ?? "";
            IEnumerable<string> found;
            try { found = Directory.Exists(root) ? Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories) : File.Exists(root) ? [root] : []; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (string path in found)
            {
                try { total += new FileInfo(path).Length; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                if (total > MaxFilesBytes || files.Count >= FileReceiver.MaxClipboardFiles) return null;
                files.Add((path, Path.GetRelativePath(parent, path).Replace('\\', '/')));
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
        try { await SendOneAsync(channel, path, Path.GetFileName(path), progress, ct); }
        finally { channel.FileLock.Release(); }
    }

    /// <summary>
    /// Arquivos copiados (1.19.0): o anúncio e os arquivos, com o caminho relativo, sem outro envio no meio.
    /// Um arquivo que não abre aqui (em uso, sem permissão) vai vazio, para a contagem do outro lado fechar.
    /// </summary>
    public static async Task SendClipboardAsync(Channel channel, IReadOnlyList<(string Path, string Relative)> files, CancellationToken ct)
    {
        await channel.FileLock.WaitAsync(ct);
        try
        {
            await channel.SendJsonAsync(Msg.ClipboardFiles, new ClipboardFilesMsg(files.Count), ct);
            foreach (var (path, relative) in files)
            {
                try { await SendOneAsync(channel, path, relative, null, ct); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    await channel.SendJsonAsync(Msg.FileStart, new FileStartMsg(relative, 0), ct);
                    await channel.SendAsync(Msg.FileEnd, default, ct);
                }
            }
        }
        finally { channel.FileLock.Release(); }
    }

    private static async Task SendOneAsync(Channel channel, string path, string name, IProgress<int>? progress, CancellationToken ct)
    {
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
            await channel.SendJsonAsync(Msg.FileStart, new FileStartMsg(name, file.Length), ct);
            var buffer = new byte[64 * 1024];
            long sent = 0;
            int n;
            while ((n = await file.ReadAsync(buffer, ct)) > 0)
            {
                await channel.SendAsync(Msg.FileChunk, buffer.AsMemory(0, n), ct);
                sent += n;
                progress?.Report(file.Length == 0 ? 100 : (int)(sent * 100 / file.Length));
            }
            await channel.SendAsync(Msg.FileEnd, default, ct);
        }
    }
}
