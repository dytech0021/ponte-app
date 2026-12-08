using System.Security.Cryptography;
using System.Text;

namespace Ponte;

/// <summary>
/// 1.22.0, no computador acessado: as cópias grandes oferecidas a quem acessa. Cada uma guarda os caminhos daqui, e só
/// a mesma pessoa (a mesma chave ou a mesma conta, também depois de reconectar) lê os arquivos dela. Ficam as 8 últimas:
/// uma colagem em andamento continua mesmo que outra coisa seja copiada aqui.
/// </summary>
internal static class ClipboardOffers
{
    private sealed record Offer(string Id, string KeyHash, string Account, string?[] Paths);

    private static readonly List<Offer> s_offers = [];

    public static string Add(string keyHash, string account, string?[] paths)
    {
        string id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        lock (s_offers)
        {
            s_offers.Add(new(id, keyHash, account, paths));
            if (s_offers.Count > 8) s_offers.RemoveAt(0);
        }
        return id;
    }

    /// <summary>O caminho daqui de um arquivo oferecido, se a oferta existe e é de quem pede; null se não.</summary>
    public static string? Find(string id, string keyHash, string account, int index)
    {
        lock (s_offers)
        {
            var offer = s_offers.Find(o => o.Id == id);
            bool same = offer is not null && ((keyHash.Length > 0 && offer.KeyHash == keyHash) ||
                                              (account.Length > 0 && string.Equals(offer.Account, account, StringComparison.OrdinalIgnoreCase)));
            return same && index >= 0 && index < offer!.Paths.Length ? offer.Paths[index] : null;
        }
    }

    /// <summary>
    /// Os itens de uma cópia do Explorer (cada pasta antes do que há dentro dela) e os caminhos daqui (nulo nas pastas);
    /// ou, se não der para oferecer, o porquê.
    /// </summary>
    public static (OfferItem[] Items, string?[] Paths, string Problem) Build(string[] roots)
    {
        var items = new List<OfferItem>();
        var paths = new List<string?>();
        long total = 0;
        string problem = "";
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 };

        bool Add(string? path, string relative, long size, bool dir, DateTime written)
        {
            if (relative.Length > 259) problem = $"o caminho \"{relative[..60]}...\" é longo demais para o Windows colar";
            else if (items.Count >= VirtualFiles.MaxItems) problem = "a cópia tem mais de 100.000 arquivos e pastas";
            else if ((total += size) > VirtualFiles.MaxBytes) problem = $"a cópia passa de 300 GB (mais de {FileReceiver.Size(total)})";
            if (problem.Length > 0) return false;
            items.Add(new(relative, size, dir, written.ToFileTimeUtc()));
            paths.Add(dir ? null : path);
            return true;
        }

        bool Walk(DirectoryInfo dir, string relative)
        {
            if (!Add(null, relative, 0, true, dir.LastWriteTimeUtc)) return false;
            // Atalhos de pasta (junções) ficam de fora: podem apontar para cima e nunca acabar.
            foreach (var sub in dir.EnumerateDirectories("*", options))
                if ((sub.Attributes & FileAttributes.ReparsePoint) == 0 && !Walk(sub, relative + "\\" + sub.Name)) return false;
            foreach (var file in dir.EnumerateFiles("*", options))
                if (!Add(file.FullName, relative + "\\" + file.Name, file.Length, false, file.LastWriteTimeUtc)) return false;
            return true;
        }

        try
        {
            foreach (string root in roots)
            {
                string trimmed = root.TrimEnd('\\');
                string name = Path.GetFileName(trimmed);
                if (name.Length == 0) name = trimmed.Replace(":", "");
                bool ok = Directory.Exists(trimmed) ? Walk(new DirectoryInfo(trimmed), name)
                    : !File.Exists(trimmed) || new FileInfo(trimmed) is var file && Add(file.FullName, name, file.Length, false, file.LastWriteTimeUtc);
                if (!ok) return ([], [], problem);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ([], [], "não foi possível ler a pasta copiada (" + ex.Message + ")");
        }
        return items.Count == 0 ? ([], [], "não há nada para copiar") : ([.. items], [.. paths], "");
    }

    /// <summary>Os itens que chegam de lá passam pelo mesmo filtro dos nomes recebidos: nada de "..", nem caminho fora da pasta do Ctrl+V.</summary>
    public static OfferItem[]? Clean(OfferItem[]? items)
    {
        if (items is null || items.Length is 0 or > VirtualFiles.MaxItems) return null;
        var clean = new OfferItem[items.Length];
        long total = 0;
        for (int i = 0; i < items.Length; i++)
        {
            var item = items[i];
            string path = string.Join('\\', (item?.Path ?? "").Replace('/', '\\').Split('\\')
                .Where(p => p.Length > 0 && p != "." && p != "..").Take(64).Select(FileReceiver.SafeName));
            if (item is null || path.Length is 0 or > 259 || item.Size < 0 || (total += item.Dir ? 0 : item.Size) > VirtualFiles.MaxBytes) return null;
            clean[i] = new(path, item.Dir ? 0 : item.Size, item.Dir, item.Time);
        }
        return clean;
    }

    /// <summary>O pedido de um pedaço: pedido, item, posição, tamanho e o Id da oferta.</summary>
    public static byte[] Request(int id, int index, long offset, int count, string offer)
    {
        byte[] name = Encoding.UTF8.GetBytes(offer);
        var p = new byte[20 + name.Length];
        BitConverter.TryWriteBytes(p.AsSpan(0), id);
        BitConverter.TryWriteBytes(p.AsSpan(4), index);
        BitConverter.TryWriteBytes(p.AsSpan(8), offset);
        BitConverter.TryWriteBytes(p.AsSpan(16), count);
        name.CopyTo(p, 20);
        return p;
    }
}
