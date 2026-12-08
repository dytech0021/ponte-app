using System.Buffers;
using System.Buffers.Binary;
using System.Text.Json;

namespace Ponte;

/// <summary>Erro com mensagem pronta para mostrar ao usuário.</summary>
internal sealed class PonteException(string message) : Exception(message);

internal enum Msg : byte
{
    Hello = 1, Challenge = 2, AuthResponse = 3, AuthResult = 4,
    Frame = 10, Cursor = 11, Audio = 12, CursorPos = 13,
    Mouse = 20, Key = 21, Text = 22,
    Clipboard = 30,
    /// <summary>1.19.0, os dois sentidos: imagem copiada (PNG). Só para quem declarou <see cref="Caps.ClipboardPlus"/>.</summary>
    ClipboardImage = 31,
    /// <summary>1.19.0, os dois sentidos: JSON com Count; os Count arquivos seguintes (FileStart, com o caminho relativo)
    /// são arquivos copiados e vão para a área de transferência de quem recebe. Só para quem declarou <see cref="Caps.ClipboardPlus"/>.</summary>
    ClipboardFiles = 32,
    /// <summary>1.21.0, de quem manda os arquivos copiados: a cópia parou no meio (copiaram outra coisa, ou lá recusaram);
    /// quem recebe descarta o que chegou dela. Só para quem declarou <see cref="Caps.BigClipboard"/>.</summary>
    ClipboardFilesStop = 33,
    /// <summary>1.21.0, de quem recebe os arquivos copiados: não dá para receber a cópia (falta espaço, por exemplo); o texto
    /// é o motivo. Quem manda para, e manda <see cref="ClipboardFilesStop"/>. Só para quem declarou <see cref="Caps.BigClipboard"/>.</summary>
    ClipboardFilesRefused = 34,
    /// <summary>1.22.0, do controlado: uma cópia grande que fica oferecida (JSON <see cref="ClipboardOfferMsg"/>). Nada vem
    /// até o Ctrl+V daqui; aí cada arquivo é pedido aos pedaços (<see cref="OfferRead"/>). Só para quem declarou <see cref="Caps.ClipboardOffer"/>.</summary>
    ClipboardOffer = 35,
    /// <summary>1.22.0, do visualizador: um pedaço de um arquivo oferecido. Pedido (int), item (int), posição (long),
    /// tamanho (int) e o Id da oferta em UTF-8.</summary>
    OfferRead = 36,
    /// <summary>1.22.0, do controlado: a resposta de <see cref="OfferRead"/>. Pedido (int), 1 e os bytes; ou 0 e o motivo do erro em UTF-8.</summary>
    OfferData = 37,
    FileStart = 40, FileChunk = 41, FileEnd = 42,
    Settings = 50, VideoStart = 51, VideoData = 52, VideoStatus = 53, VideoFeedback = 54,
    Notice = 60,
    Ping = 70, Pong = 71, Restart = 72, RestartResult = 73,
    /// <summary>1.17.0: Ctrl+Alt+Del de verdade (a tela segura do Windows), pelo serviço do Ponte do outro lado.</summary>
    SecureAttention = 74,
    /// <summary>1.17.1, do controlado: 1 byte, 1 quando o foco entrou num campo de texto e 0 quando saiu.</summary>
    TextFocus = 75,
    Bye = 99,
}

// Os campos com valor padrão vieram depois da 1.1: uma versão anterior simplesmente não os manda nem os lê.

/// <summary>O que cada lado sabe fazer além do básico. Vai no Hello (visualizador) e no AuthResult (controlado), a partir da 1.5.0.</summary>
internal static class Caps
{
    /// <summary>Visualizador: grava os arquivos que chegam. Controlado: não usado.</summary>
    public const int Files = 1;
    /// <summary>Visualizador: desenha o ponteiro que chega em <see cref="Msg.Cursor"/>. Controlado: envia o ponteiro.</summary>
    public const int Cursor = 2;
    /// <summary>Visualizador: toca o som de <see cref="Msg.Audio"/>. Controlado: transmite o som, se pedido em Settings.</summary>
    public const int Audio = 4;
    public const int Video = 8;
    /// <summary>Só no AuthResult (1.14.0): o controlado é um celular. O texto vai pronto e há Voltar, Início e Apps (<see cref="PhoneKeys"/>).</summary>
    public const int Phone = 16;
    public const int Management = 32;
    /// <summary>Só no AuthResult (1.16.0): Settings com Screen = <see cref="ScreenInfo.All"/> transmite todas as telas numa imagem só.</summary>
    public const int AllScreens = 64;
    /// <summary>Só no AuthResult (1.17.0): entende <see cref="Msg.SecureAttention"/> (Ctrl+Alt+Del). Se o serviço não estiver instalado, responde com um aviso.</summary>
    public const int SecureAttention = 128;
    /// <summary>1.17.1. Visualizador: quer saber quando o foco entra num campo de texto (abre o teclado do celular).
    /// Controlado: manda <see cref="Msg.TextFocus"/>.</summary>
    public const int TextFocus = 256;
    /// <summary>1.19.0, os dois lados: entende <see cref="Msg.ClipboardImage"/> e <see cref="Msg.ClipboardFiles"/> (copiar e colar
    /// imagens, arquivos e pastas). Sem este bit do outro lado, só o texto vai.</summary>
    public const int ClipboardPlus = 512;
    /// <summary>1.21.0, os dois lados: cópias de arquivos até 10 GB e 100.000 arquivos, com o total no anúncio,
    /// <see cref="Msg.ClipboardFilesStop"/> e <see cref="Msg.ClipboardFilesRefused"/>. Sem este bit do outro lado, valem 1 GB e 5.000.</summary>
    public const int BigClipboard = 1024;
    /// <summary>1.22.0, visualizador: aceita cópias grandes oferecidas (<see cref="Msg.ClipboardOffer"/>), que vêm no Ctrl+V.
    /// Controlado: oferece e atende os pedidos.</summary>
    public const int ClipboardOffer = 2048;
}

/// <summary>Teclas que um celular controlado entende como os botões dele (1.14.0).</summary>
internal static class PhoneKeys
{
    public const int Back = 0xA6;    // VK_BROWSER_BACK
    public const int Home = 0xAC;    // VK_BROWSER_HOME
    public const int Recents = 0x5D; // VK_APPS
}

/// <summary>
/// Key é a chave pública do visualizador (SPKI em base64); é por ela que o outro lado o reconhece nas próximas vezes.
/// Caps nulo é um visualizador anterior à 1.5.0. Ticket (1.17.0) é o bilhete da conta liberada de quem acessa, preso a essa chave.
/// </summary>
internal sealed record HelloMsg(string Name, string User, string Version, string? Key = null, int? Caps = null, bool Resume = false, string? Ticket = null);
/// <summary>
/// Trusted avisa que a chave do visualizador já está autorizada: basta a assinatura, sem senha nem aceite.
/// Ticket (1.17.0) é o bilhete da conta liberada do computador acessado, preso à chave do certificado dele.
/// </summary>
internal sealed record ChallengeMsg(bool HasPassword, string Salt, int Iterations, string Nonce, bool Trusted = false, string? Ticket = null);
/// <summary>
/// Proof nulo significa "sem senha: peça permissão a quem está na frente do computador".
/// Signature prova a posse da chave enviada no Hello; Remember pede para ficar autorizado depois de entrar com a senha.
/// </summary>
internal sealed record AuthResponseMsg(string? Proof, string? Signature = null, bool Remember = false);
/// <summary>X e Y (1.16.0) são a posição da tela na área de trabalho de lá; antes vinham sempre zero.</summary>
internal sealed record ScreenInfo(int Index, int Width, int Height, bool Primary, int X = 0, int Y = 0)
{
    /// <summary>O Screen do Settings que pede todas as telas juntas, com o tamanho da área de trabalho inteira.</summary>
    public const int All = -1;
}
/// <summary>Paired diz ao visualizador que ele está na lista de autorizados do outro computador; Version é a versão do Ponte de lá.</summary>
internal sealed record AuthResultMsg(bool Ok, string Reason, string HostName, ScreenInfo[] Screens, bool Paired = false, string Version = "", int Caps = 0);
/// <summary>
/// Audio pede (ou dispensa) o som do computador controlado. IdleSeconds (1.13.0) é o tempo sem uso (sem mouse, teclado
/// ou toque) depois do qual quem acessa quer a sessão encerrada: 0 é nunca, e nulo deixa valer o do computador controlado.
/// </summary>
internal sealed record SettingsMsg(int Screen, int Quality, bool Audio = false, VideoOptions? Video = null, int? IdleSeconds = null);
internal sealed record FileStartMsg(string Name, long Size);
/// <summary>Quantos arquivos copiados vêm a seguir (1.19.0); Bytes (1.21.0) é o total deles, para quem recebe conferir o espaço e mostrar o andamento.</summary>
internal sealed record ClipboardFilesMsg(int Count, long Bytes = 0);
/// <summary>Um item de uma cópia oferecida (1.22.0): caminho a partir do que foi copiado, tamanho, se é pasta, e a data (FILETIME UTC).</summary>
internal sealed record OfferItem(string Path, long Size, bool Dir = false, long Time = 0);
/// <summary>Uma cópia grande oferecida (1.22.0): o Id para os pedidos e os itens, cada pasta antes do que há dentro dela.</summary>
internal sealed record ClipboardOfferMsg(string Id, OfferItem[] Items);

/// <summary>
/// Mensagens sobre o fluxo cifrado: 1 byte de tipo, 4 de tamanho e o conteúdo.
/// Antes da autenticação o tamanho aceito é pequeno, para um desconhecido não conseguir ocupar memória.
/// </summary>
internal sealed class Channel(Stream stream) : IAsyncDisposable
{
    public const int MaxPayload = 64 * 1024 * 1024;

    private readonly SemaphoreSlim _writeLock = new(1, 1);
    public readonly SemaphoreSlim FileLock = new(1, 1);
    // A cópia de arquivos que está indo por este canal (1.21.0): uma cópia nova, ou a recusa de lá, a interrompe.
    private CancellationTokenSource? _outgoingCopy;
    public int Limit = 8 * 1024;

    public void StartOutgoingCopy(CancellationTokenSource copy) => CancelCopy(Interlocked.Exchange(ref _outgoingCopy, copy));
    public void EndOutgoingCopy(CancellationTokenSource copy) => Interlocked.CompareExchange(ref _outgoingCopy, null, copy);
    /// <summary>Interrompe a cópia de arquivos que está indo. Ela para entre um pedaço e outro, nunca no meio de uma mensagem.</summary>
    public void StopOutgoingCopy() => CancelCopy(Volatile.Read(ref _outgoingCopy));

    private static void CancelCopy(CancellationTokenSource? copy)
    {
        try { copy?.Cancel(); }
        catch (ObjectDisposedException) { }
    }
    public long BytesReceived, BytesSent;

    // Até este tamanho o cabeçalho e o conteúdo saem numa escrita só. Em duas, cada movimento de mouse, tecla e trecho
    // de som virava dois registros cifrados e dois pacotes na rede (a conexão não junta escritas pequenas).
    private const int JoinedLimit = 16 * 1024 - 5;

    public async Task SendAsync(Msg type, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        bool joined = payload.Length <= JoinedLimit;
        byte[] head = joined ? ArrayPool<byte>.Shared.Rent(5 + payload.Length) : new byte[5];
        head[0] = (byte)type;
        BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(1), payload.Length);
        if (joined) payload.CopyTo(head.AsMemory(5));
        try
        {
            await _writeLock.WaitAsync(ct);
            try
            {
                await stream.WriteAsync(head.AsMemory(0, joined ? 5 + payload.Length : 5), ct);
                if (!joined) await stream.WriteAsync(payload, ct);
                await stream.FlushAsync(ct);
            }
            finally
            {
                _writeLock.Release();
            }
        }
        finally
        {
            if (joined) ArrayPool<byte>.Shared.Return(head);
        }
        Interlocked.Add(ref BytesSent, payload.Length + 5);
    }

    public Task SendJsonAsync<T>(Msg type, T value, CancellationToken ct) =>
        SendAsync(type, JsonSerializer.SerializeToUtf8Bytes(value), ct);

    /// <summary>Próxima mensagem, ou null quando o outro lado fechou a conexão.</summary>
    public async Task<(Msg Type, byte[] Payload)?> ReadAsync(CancellationToken ct)
    {
        var header = new byte[5];
        if (!await ReadExactAsync(header, ct)) return null;
        int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(1));
        if (length < 0 || length > Limit) throw new InvalidDataException("Mensagem com tamanho inválido.");
        var payload = new byte[length];
        if (length > 0 && !await ReadExactAsync(payload, ct)) return null;
        Interlocked.Add(ref BytesReceived, length + 5);
        return ((Msg)header[0], payload);
    }

    public async Task<T> ExpectAsync<T>(Msg type, CancellationToken ct)
    {
        var m = await ReadAsync(ct) ?? throw new PonteException("O outro computador encerrou a conexão.");
        if (m.Type != type) throw new InvalidDataException($"Esperava {type}, veio {m.Type}.");
        return FromJson<T>(m.Payload);
    }

    public static T FromJson<T>(byte[] payload) =>
        JsonSerializer.Deserialize<T>(payload) ?? throw new InvalidDataException("Mensagem vazia.");

    private async Task<bool> ReadExactAsync(byte[] buffer, CancellationToken ct)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(read), ct);
            if (n == 0) return false;
            read += n;
        }
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        try { await stream.DisposeAsync(); }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }
}
