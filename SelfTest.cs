using System.Diagnostics;
using System.Drawing.Imaging;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Ponte;

/// <summary>
/// Teste de ponta a ponta numa máquina só: sobe o lado controlado em 127.0.0.1, conecta o lado
/// visualizador e confere autenticação, imagem, mouse, teclado, arquivos e área de transferência.
/// Com --relay, o caminho passa pelo servidor de retransmissão e a conexão é feita pelo ID.
/// </summary>
internal static partial class SelfTest
{
    public static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    public static async Task<int> RunAsync(string dir, string? relay, bool onlyVideo = false, bool onlyAccount = false, bool onlyFrame = false, bool onlyPaste = false)
    {
        Directory.CreateDirectory(dir);
        SessionLog.Folder = dir;
        File.Delete(SessionLog.FilePath);
        var log = new StringBuilder();
        bool allOk = true;
        // Além do resultado final, cada linha vai na hora para um arquivo à parte: se o teste travar, dá para ver onde.
        string progress = Path.Combine(dir, "andamento.txt");
        File.WriteAllText(progress, "");
        void Check(string name, bool ok, string detail = "", bool skipped = false)
        {
            if (!skipped) allOk &= ok;
            string line = $"[{(skipped ? "NÃO VERIFICADO" : ok ? "OK" : "FALHA")}] {name}{(detail.Length > 0 ? "  (" + detail + ")" : "")}";
            log.AppendLine(line);
            File.AppendAllText(progress, line + Environment.NewLine);
        }

        try
        {
            // --so-quadro: só a codificação e a decodificação do quadro, sem rede, sem mouse e sem som (segundos).
            if (onlyFrame) { CheckFrameBands(Check); CheckSwitchKeys(Check); CheckZoom(Check); }
            // --so-colar: só a colagem pelo Windows de uma cópia oferecida, sem rede (segundos).
            else if (onlyPaste) await CheckPasteAsync(dir, Check);
            else if (onlyAccount) await CheckAccountAsync(dir, Check);
            else await RunChecksAsync(dir, relay, Check, onlyVideo);
        }
        catch (Exception ex)
        {
            // Com o começo da pilha: sem ela, uma falha que só acontece de vez em quando não diz onde foi.
            string where = string.Join(" < ", (ex.StackTrace ?? "").Split((char)10, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(6));
            Check("execução do teste", false, $"{ex.GetType().Name}: {ex.Message} [{where}]");
        }
        log.AppendLine(allOk ? "RESULTADO: tudo certo" : "RESULTADO: houve falha");
        File.WriteAllText(Path.Combine(dir, "autoteste.txt"), log.ToString(), new UTF8Encoding(true));
        return allOk ? 0 : 1;
    }

    private delegate void Checker(string name, bool ok, string detail = "", bool skipped = false);

    private static async Task RunChecksAsync(string dir, string? relay, Checker check, bool onlyVideo)
    {
        var ct = CancellationToken.None;
        string received = Path.Combine(dir, "recebidos-no-controlado"), receivedBack = Path.Combine(dir, "recebidos-no-visualizador");

        var hostConfig = AppConfig.Load(Path.Combine(dir, "perfil-controlado"));
        hostConfig.ListenPort = FreePort();
        hostConfig.DirectEnabled = true;
        hostConfig.RelayServer = relay ?? "";
        string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
        hostConfig.SetPassword(password);

        // A pasta pode ser de uma rodada anterior: nada de autorização antiga interferindo.
        hostConfig.Trusted.Clear();

        var viewerConfig = AppConfig.Load(Path.Combine(dir, "perfil-visualizador"));
        viewerConfig.RelayServer = relay ?? "";
        viewerConfig.KnownHosts.Clear();
        viewerConfig.Saved.Clear();

        // 1.17.0: conta obrigatória dos dois lados. As sessões de teste usam bilhetes de uma chave de teste.
        Ticket.GiveTestTicket(hostConfig, "controlado@autoteste");
        Ticket.GiveTestTicket(viewerConfig, "visualizador@autoteste");
        CheckTickets(hostConfig, viewerConfig, check);

        using var host = new HostService(hostConfig) { ReceiveDir = received };
        host.Start(IPAddress.Loopback);
        string target = $"127.0.0.1:{hostConfig.ListenPort}";
        if (relay is not null)
        {
            for (int i = 0; i < 100 && !host.RelayOnline; i++) await Task.Delay(100);
            check("registro do ID no servidor de retransmissão", host.RelayOnline, host.RelayStatus);
            target = hostConfig.Id;
        }
        check("caminho testado", true, relay is null ? $"direto, {target}" : $"por ID {Security.FormatId(target)} via {relay}");
        check("modo de execução", true, $"versão {Updater.Current}, {(Elevation.IsElevated ? "como administrador" : "sem administrador")}");

        // Bolinha de online dos salvos: o controlado aberto aparece online (pelo IP e, com servidor, pelo ID); uma
        // porta e um ID sem ninguém aparecem offline.
        int closedPort = FreePort();
        var probe = new List<SavedEntry>
        {
            new() { Key = $"ip:127.0.0.1:{hostConfig.ListenPort}", Address = $"127.0.0.1:{hostConfig.ListenPort}" },
            new() { Key = $"ip:127.0.0.1:{closedPort}", Address = $"127.0.0.1:{closedPort}" },
        };
        if (relay is not null)
        {
            probe.Add(new() { Key = "id:" + hostConfig.Id, Address = hostConfig.Id });
            probe.Add(new() { Key = "id:100000000", Address = "100000000" });
        }
        var seen = await Presence.CheckAsync(viewerConfig, probe, ct);
        bool Is(string key, bool expected) => seen.TryGetValue(key, out bool on) && on == expected;
        check("bolinha de online: Ponte aberto aparece online e ausente, offline",
            Is(probe[0].Key, true) && Is(probe[1].Key, false) && (relay is null || (Is(probe[2].Key, true) && Is(probe[3].Key, false))),
            string.Join(", ", probe.Select(p => $"{p.Key}={(seen.TryGetValue(p.Key, out bool on) ? on ? "online" : "offline" : "sem resposta")}")));

        // Início com o Windows: grava, lê e remove uma entrada de teste, sem tocar na do Ponte de uso.
        const string testEntry = "Ponte-autoteste", testCommand = "\"C:\\teste\\Ponte.exe\" --inicio";
        Autostart.Write(testEntry, null);
        bool created = Autostart.Write(testEntry, testCommand);
        string? stored = Autostart.Read(testEntry);
        Autostart.Write(testEntry, null);
        check("início com o Windows grava e remove a entrada", created && stored == testCommand && Autostart.Read(testEntry) is null);

        // QR Code do aplicativo para celular: as matrizes têm de ser as de uma implementação de referência
        // (biblioteca qrcode do Python, modo byte, nível M), comparadas pelo SHA-256 dos módulos.
        var qrCases = new (string Text, int Mask, string Sha)[]
        {
            ("http://192.168.100.200:7413/Ponte.apk", 0, "8000e241130d4f3ccc476568c81a3c7e7f05585fa2cf3baa11b6c0fdac3e2a99"),
            (new string('A', 120) + " fim do texto com versão 8", 5, "4d273c2662ec914dbfb78400a9967def3445d077c96ddc362e832d4dac644912"),
            (new string('Z', 190), 0, "c071dd59ee6aafd34d2925898bc0166fff0b96c27c6bb351e93d2eabe6a194b8"),
        };
        var qrWrong = qrCases.Where(c => QrHash(QrCode.Encode(c.Text, c.Mask)) != c.Sha).Select(c => $"{c.Text.Length} letras, máscara {c.Mask}").ToList();
        check("QR Code igual ao da implementação de referência", qrWrong.Count == 0, string.Join("; ", qrWrong));
        check("arquivo que não é APK não passa pela conferência de assinatura", AndroidApp.SignerDigest(RandomNumberGenerator.GetBytes(4096)) is null);
        CheckFrameBands(check);
        CheckSwitchKeys(check);
        CheckZoom(check);
        if (!onlyVideo) await CheckAccountAsync(dir, check);
        if (relay is not null) await CheckAndroidAppAsync(viewerConfig, check);

        Task<ViewerSession> Connect(string? typed) => ViewerSession.ConnectAsync(viewerConfig, target,
            () => Task.FromResult(typed), () => Task.FromResult(true), receivedBack, ct);

        async Task<string> Refused(string? typed)
        {
            try
            {
                await (await Connect(typed)).DisposeAsync();
                return "";
            }
            catch (PonteException ex) { return ex.Message; }
        }

        // 0. Conta: sem bilhete de um dos lados, não há sessão (e a senha nem chega a ser pedida).
        string savedTicket = hostConfig.Ticket;
        hostConfig.Ticket = "";
        string noHostAccount = await Refused(password);
        hostConfig.Ticket = savedTicket;
        check("aparelho acessado sem conta liberada não é acessado", noHostAccount.Contains("conta liberada"), noHostAccount);
        savedTicket = viewerConfig.Ticket;
        viewerConfig.Ticket = "";
        string noViewerAccount = await Refused(password);
        viewerConfig.Ticket = savedTicket;
        check("sem conta liberada não se acessa outro aparelho", noViewerAccount.Contains("conta liberada"), noViewerAccount);

        // 1. Autenticação
        string reason = await Refused("senha-errada");
        check("senha errada é recusada", reason.Length > 0, reason);

        host.AskPermission = _ => Task.FromResult(Permission.Refuse);
        reason = await Refused("");
        check("pedido sem senha recusado na tela não entra", reason.Length > 0, reason);

        host.AskPermission = _ => Task.FromResult(Permission.Once);
        var prompted = await Connect("");
        check("pedido sem senha aceito na tela entra", true, prompted.HostName);
        check("aceite simples não deixa o computador autorizado", !prompted.Paired && hostConfig.TrustedSnapshot().Length == 0);
        prompted.Start();
        await prompted.DisposeAsync();
        await WaitAsync(() => host.Current is null);
        await WaitAsync(() => File.Exists(SessionLog.FilePath) && File.ReadAllText(SessionLog.FilePath).Contains("controlado: fim"));
        string[] sessionLines = File.Exists(SessionLog.FilePath) ? File.ReadAllLines(SessionLog.FilePath) : [];
        check("registro de sessões anota início, fim e motivo dos dois lados",
            sessionLines.Any(l => l.Contains("controlado: começou")) && sessionLines.Any(l => l.Contains("acessando: começou")) &&
            sessionLines.Any(l => l.Contains("controlado: fim") && l.Contains("o outro computador encerrou")) &&
            sessionLines.Any(l => l.Contains("acessando: fim") && l.Contains("encerrada neste computador")),
            string.Join(" | ", sessionLines.Select(l => l.Length > 160 ? l[..160] : l)));

        // 2. Sessão com senha
        var session = await Connect(password);
        check("senha correta entra", true, session.HostName);
        var firstFrame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.FrameUpdated += () => firstFrame.TrySetResult();
        var pointer = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.PointerChanged += payload => pointer.TrySetResult(payload);
        (int X, int Y, bool Inside)? reported = null;
        session.PointerMoved += (x, y, inside) => reported = (x, y, inside);
        long soundSamples = 0;
        int soundPeak = 0;
        session.SoundReceived += (samples, _, _) =>
        {
            Interlocked.Add(ref soundSamples, samples.Length);
            foreach (short sample in samples) soundPeak = Math.Max(soundPeak, Math.Abs((int)sample));
        };
        var watch = Stopwatch.StartNew();
        session.Start();
        bool gotFrame = await Task.WhenAny(firstFrame.Task, Task.Delay(15000)) == firstFrame.Task;
        check("primeira imagem recebida", gotFrame, $"{watch.ElapsedMilliseconds} ms, {session.BytesReceived / 1024} KB");

        var primary = Screen.PrimaryScreen!.Bounds;
        lock (session.CanvasLock)
        {
            var canvas = session.Canvas;
            check("imagem tem o tamanho da tela", canvas is not null && canvas.Width == primary.Width && canvas.Height == primary.Height,
                canvas is null ? "sem imagem" : $"{canvas.Width} x {canvas.Height}");
            canvas?.Save(Path.Combine(dir, "quadro.png"), ImageFormat.Png);
        }

        if (onlyVideo)
        {
            await CheckVideoAsync(session, viewerConfig, relay, dir, check);
            await session.DisposeAsync();
            return;
        }

        // Outra pessoa (outro aparelho, outra conta) com a sessão em andamento: recusada.
        var otherConfig = AppConfig.Load(Path.Combine(dir, "perfil-outra-pessoa"));
        otherConfig.RelayServer = relay ?? "";
        otherConfig.KnownHosts.Clear();
        Ticket.GiveTestTicket(otherConfig, "outra-pessoa@autoteste");
        try
        {
            await (await ViewerSession.ConnectAsync(otherConfig, target, () => Task.FromResult<string?>(password), () => Task.FromResult(true), receivedBack, ct)).DisposeAsync();
            reason = "";
        }
        catch (PonteException ex) { reason = ex.Message; }
        check("segunda sessão simultânea de outra pessoa é recusada", reason.Contains("andamento"), reason);

        // A mesma pessoa conectando de novo (o celular que saiu sem avisar): a nova assume e a antiga é encerrada com
        // aviso (1.20.1). Antes ficava "Já existe uma sessão em andamento" até a antiga cair sozinha.
        var oldClosed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Closed += why => oldClosed.TrySetResult(why);
        var oldSession = session;
        string takeover = "";
        try { session = await Connect(password); }
        catch (PonteException ex) { takeover = ex.Message; }
        string? oldReason = await Task.WhenAny(oldClosed.Task, Task.Delay(10000)) == oldClosed.Task ? oldClosed.Task.Result : null;
        check("a mesma conta conectando de novo assume a sessão e a antiga é avisada",
            takeover.Length == 0 && session != oldSession && host.Current is not null && oldReason == HostSession.ReplacedReason,
            takeover.Length > 0 ? takeover : $"motivo na antiga: {oldReason ?? "não fechou em 10 s"}");
        if (session != oldSession)
        {
            await oldSession.DisposeAsync();
            firstFrame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var takenFrame = firstFrame;
            session.FrameUpdated += () => takenFrame.TrySetResult();
            pointer = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            var takenPointer = pointer;
            session.PointerChanged += payload => takenPointer.TrySetResult(payload);
            session.PointerMoved += (x, y, inside) => reported = (x, y, inside);
            session.SoundReceived += (samples, _, _) =>
            {
                Interlocked.Add(ref soundSamples, samples.Length);
                foreach (short sample in samples) soundPeak = Math.Max(soundPeak, Math.Abs((int)sample));
            };
            session.Start();
            check("a sessão que assumiu recebe imagem", await Task.WhenAny(takenFrame.Task, Task.Delay(15000)) == takenFrame.Task);
        }

        // O ponteiro do mouse vem à parte da imagem: logo no começo e, depois, só quando muda de forma.
        byte[]? shape = await Task.WhenAny(pointer.Task, Task.Delay(5000)) == pointer.Task ? pointer.Task.Result : null;
        using (var remotePointer = shape is null ? null : RemotePointer.FromPayload(shape))
        {
            check("forma do ponteiro do mouse chega ao visualizador", shape is not null && (remotePointer is not null || shape[0] == 0),
                shape is null ? "não chegou" : remotePointer is null ? "escondido no momento"
                    : $"{remotePointer.Size.Width} x {remotePointer.Size.Height}, ponto ativo em {remotePointer.HotSpot.X},{remotePointer.HotSpot.Y}");
        }
        if (shape is { Length: > 5 }) File.WriteAllBytes(Path.Combine(dir, "ponteiro.png"), shape[5..]);

        // As outras formas comuns, entre elas a barra de texto, que no Windows não tem cor própria: inverte a de baixo.
        var shapes = new (string Name, Cursor Cursor)[] { ("texto", Cursors.IBeam), ("mao", Cursors.Hand), ("redimensionar", Cursors.SizeNWSE), ("cruz", Cursors.Cross) };
        var broken = new List<string>();
        foreach (var (name, cursor) in shapes)
        {
            byte[]? encoded = PointerWatcher.Encode(cursor.Handle);
            using var decoded = encoded is null ? null : RemotePointer.FromPayload(encoded);
            if (decoded is null) broken.Add(name);
            else File.WriteAllBytes(Path.Combine(dir, $"ponteiro-{name}.png"), encoded![5..]);
        }
        check("ponteiros de texto, mão, redimensionar e cruz viram imagem", broken.Count == 0, string.Join(", ", broken));

        string thumbnail = Path.Combine(dir, "miniatura.jpg");
        bool thumbnailOk = session.SaveThumbnail(thumbnail);
        if (thumbnailOk)
        {
            using var small = Image.FromFile(thumbnail);
            thumbnailOk = small.Width == 320 && small.Height == 180;
        }
        check("miniatura da tela é gravada", thumbnailOk);

        // Ctrl+Alt+Del (1.17.0): o pedido chega ao controlado, que chama o serviço (aqui simulado, para não abrir a
        // tela segura de verdade); quando não dá, o motivo volta como aviso para quem acessa.
        string? sasAnswer = "teste: o serviço simulado recusou o Ctrl+Alt+Del";
        int sasCalls = 0;
        WindowsHost.SecureAttentionOverride = () => { Interlocked.Increment(ref sasCalls); return sasAnswer; };
        var sasNotice = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Action<string> onSasNotice = text => sasNotice.TrySetResult(text);
        session.Notice += onSasNotice;
        await session.SendSecureAttentionAsync();
        bool sasTold = await Task.WhenAny(sasNotice.Task, Task.Delay(5000)) == sasNotice.Task && sasNotice.Task.Result == sasAnswer;
        sasAnswer = null;
        await session.SendSecureAttentionAsync();
        await WaitAsync(() => Volatile.Read(ref sasCalls) == 2, 30);
        session.Notice -= onSasNotice;
        WindowsHost.SecureAttentionOverride = null;
        check("Ctrl+Alt+Del chega ao controlado e o motivo de não dar volta como aviso", session.HostHasSecureAttention && sasTold && sasCalls == 2,
            $"oferecido={session.HostHasSecureAttention}, aviso={sasTold}, pedidos={sasCalls}");

        // Campo de texto (1.17.1): com o foco numa caixa de texto o controlado diz que sim; num botão, que não.
        var (onText, onButton) = ProbeTextFocus();
        check("foco num campo de texto é percebido (para o celular abrir o teclado)", onText is null || (onText == true && onButton == false),
            onText is null ? "a janela de teste não ficou em primeiro plano" : $"caixa de texto={onText}, botão={onButton}", skipped: onText is null);

        await Task.Run(() => CheckPartialRepaint(session, check));
        await Task.Run(() => CheckZoomWindow(session, check));

        // 3. Mouse: move o cursor de verdade, confere e devolve ao lugar.
        var notice = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Notice += text => notice.TrySetResult(text);
        Native.GetCursorPos(out var before);
        int tx = primary.Width / 2 + 37, ty = primary.Height / 2 + 21;
        await session.SendMouseAsync((int)Math.Round(tx * 65535.0 / (primary.Width - 1)), (int)Math.Round(ty * 65535.0 / (primary.Height - 1)), 0, 0);
        await Task.Delay(400);
        if (InputInjector.LastBlocked)
        {
            // Com uma janela de administrador em primeiro plano o Windows recusa a entrada; o que dá para
            // conferir nessa hora é se o visualizador foi avisado.
            bool warned = await Task.WhenAny(notice.Task, Task.Delay(3000)) == notice.Task;
            check("mouse e teclado remotos", false, "há uma janela de administrador em primeiro plano e o Windows bloqueia a entrada", skipped: true);
            check("bloqueio de entrada é avisado ao visualizador", warned);
        }
        else
        {
            Native.GetCursorPos(out var after);
            check("mouse remoto move o cursor", Math.Abs(after.X - (primary.X + tx)) <= 2 && Math.Abs(after.Y - (primary.Y + ty)) <= 2,
                $"pedido {primary.X + tx},{primary.Y + ty}; ficou em {after.X},{after.Y}");

            // A posição do ponteiro volta ao visualizador, para o celular desenhá-lo onde ele está.
            await WaitAsync(() => reported is { Inside: true } r && (int)Math.Round(r.X * (primary.Width - 1) / 65535.0) == after.X - primary.X, 20);
            var told = reported;
            check("posição do ponteiro chega ao visualizador", told is { Inside: true } &&
                    (int)Math.Round(told.Value.X * (primary.Width - 1) / 65535.0) == after.X - primary.X &&
                    (int)Math.Round(told.Value.Y * (primary.Height - 1) / 65535.0) == after.Y - primary.Y,
                told is { } t ? $"{t.X},{t.Y} na escala de 0 a 65535" : "não chegou");

            // Precisão: o ponto da janela da sessão tem de virar o pixel exato de lá, com a imagem no
            // tamanho real e com ela reduzida (que é quando as contas arredondam).
            var misses = new List<string>();
            foreach (double zoom in new[] { 1.0, 0.61 })
            {
                var view = new Size((int)(primary.Width * zoom), (int)(primary.Height * zoom));
                foreach (var (fx, fy) in new[] { (0.137, 0.211), (0.5, 0.5), (0.731, 0.389), (0.903, 0.847) })
                {
                    var local = new Point((int)(view.Width * fx), (int)(view.Height * fy));
                    var sent = RemoteView.ToRemote(local, view, primary.Width, primary.Height);
                    // O pixel de lá que fica debaixo do centro do pixel daqui, na área que a imagem ocupa de fato.
                    var shown = RemoteView.Fit(view, primary.Width, primary.Height);
                    int wantX = primary.X + (int)Math.Floor((local.X - shown.X + 0.5) * primary.Width / shown.Width);
                    int wantY = primary.Y + (int)Math.Floor((local.Y - shown.Y + 0.5) * primary.Height / shown.Height);
                    await session.SendMouseAsync(sent.X, sent.Y, 0, 0);
                    await Task.Delay(120);
                    Native.GetCursorPos(out var landed);
                    if (landed.X != wantX || landed.Y != wantY) misses.Add($"{zoom:0.##}x: pedido {wantX},{wantY}, ficou em {landed.X},{landed.Y}");
                }
            }
            check("mouse remoto cai no pixel exato", misses.Count == 0, string.Join("; ", misses));

            // Cada tela em uma janela (1.16.0): a imagem vira a área de trabalho inteira e o ponto de cada janela,
            // que mostra só a sua tela, tem de cair no pixel exato daquela tela.
            await CheckAllScreensAsync(session, primary, check);

            // Arrastar: apertar na barra de título de uma janela, mover e soltar tem de levar a janela junto.
            var (dragged, dragDetail) = await DragTestWindowAsync(session, primary);
            check("arrastar uma janela pela barra de título leva a janela junto", dragged == true, dragDetail, skipped: dragged is null);

            // "Tocar duas vezes e arrastar" do celular: um clique e, logo depois, o botão apertado alguns
            // pixels adiante. Tem de arrastar a janela, e não virar clique duplo (que a maximizaria). Com o
            // botão descendo no mesmo ponto do clique, o Windows maximiza: foi o defeito da 1.5.3.
            var (tapDragged, tapDetail) = await DragTestWindowAsync(session, primary, tapFirst: true, nudge: 10);
            check("tocar duas vezes e arrastar leva a janela sem maximizar", tapDragged == true, tapDetail, skipped: tapDragged is null);
            Native.SetCursorPos(before.X, before.Y);

            // 4. Teclado: F24 não existe em teclado comum, então não interfere em nenhum programa aberto.
            const int F24 = 0x87;
            await session.SendKeyAsync(F24, false, false);
            await Task.Delay(300);
            bool down = (Native.GetAsyncKeyState(F24) & 0x8000) != 0;
            await session.SendKeyAsync(F24, true, false);
            await Task.Delay(300);
            bool up = (Native.GetAsyncKeyState(F24) & 0x8000) == 0;
            check("tecla remota é pressionada e solta", down && up, $"pressionada={down}, solta={up}");

            // Texto pronto, como o aplicativo do celular manda: acentos, símbolo, par substituto e Enter.
            const string typedText = "Ponte: ação, çãé € \U0001F600\n";
            string injected = await CaptureInjectedTextAsync(() => session.SendTextAsync(typedText));
            check("texto remoto é digitado caractere a caractere", injected == typedText, $"{injected.Length} de {typedText.Length} caracteres");
        }

        // Som: primeiro a compressão, que é só conta; depois a captura de verdade, com um tom baixo e curto.
        check("som comprimido volta parecido com o original", AdpcmKeepsSound(out string soundDetail), soundDetail);
        check("som comprimido confere com o vetor de referência", AdpcmMatchesReference());
        int shownScreen = Math.Max(0, Array.FindIndex(session.Screens, s => s.Primary));
        await session.SendSettingsAsync(shownScreen, 60, sound: true);
        await WaitAsync(() => host.Current is { SoundOn: true, SoundProblem: "" });
        if (host.Current is not { SoundOn: true, SoundProblem: "" })
        {
            check("som do computador chega ao visualizador", false, "este computador não tem saída de som em uso: " + host.Current?.SoundProblem, skipped: true);
        }
        else
        {
            using (var player = new AudioPlayer())
            {
                player.Play(Tone(180, 60, 1.0), AudioCodec.Rate, AudioCodec.Channels);
                await WaitAsync(() => Volatile.Read(ref soundPeak) > 1, 30);
            }
            bool heard = soundPeak > 1;
            check("som do computador chega ao visualizador", heard,
                heard ? $"{Interlocked.Read(ref soundSamples) / AudioCodec.Channels} amostras" : "nada foi capturado; a saída de som deve estar muda", skipped: !heard);
        }
        await session.SendSettingsAsync(shownScreen, 60, sound: false);
        check("som para quando o visualizador o dispensa", await WaitAsync(() => host.Current is { SoundOn: false }));

        // 4b. Vídeo: H.264, H.265, 4:4:4 e a volta ao modo de sempre
        await CheckVideoAsync(session, viewerConfig, relay, dir, check);

        // 5. Arquivos nos dois sentidos
        byte[] data = RandomNumberGenerator.GetBytes(300_000);
        string source = Path.Combine(dir, "envio.bin");
        File.WriteAllBytes(source, data);

        var arrived = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.FileReceived += path => arrived.TrySetResult(path);
        await session.SendFileAsync(source, null);
        string? there = await Task.WhenAny(arrived.Task, Task.Delay(10000)) == arrived.Task ? arrived.Task.Result : null;
        check("arquivo do visualizador chega ao controlado", there is not null && File.ReadAllBytes(there).AsSpan().SequenceEqual(data), there ?? "não chegou");

        var returned = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.FileReceived += path => returned.TrySetResult(path);
        await host.Current!.SendFileAsync(source, null);
        string? back = await Task.WhenAny(returned.Task, Task.Delay(10000)) == returned.Task ? returned.Task.Result : null;
        check("arquivo do controlado chega ao visualizador", back is not null && File.ReadAllBytes(back).AsSpan().SequenceEqual(data), back ?? "não chegou");

        // 6. Área de transferência: confere a entrega do texto sem mexer na área de transferência real.
        var clip = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.ClipboardReceived += content => clip.TrySetResult(content.Text ?? "");
        const string sample = "Ponte: texto de teste, com acentuação";
        await session.SendClipboardAsync(new(Text: sample));
        string? got = await Task.WhenAny(clip.Task, Task.Delay(5000)) == clip.Task ? clip.Task.Result : null;
        check("texto copiado chega ao outro lado", got == sample, got ?? "não chegou");

        // 6b. Imagem e arquivos copiados (1.19.0), nos dois sentidos: a imagem chega igual, e os arquivos com as pastas.
        var pngSample = RandomNumberGenerator.GetBytes(50_000);
        var image = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.ClipboardReceived += content => { if (content.Png is { } png) image.TrySetResult(png); };
        await session.SendClipboardAsync(new(Png: pngSample));
        byte[]? gotImage = await Task.WhenAny(image.Task, Task.Delay(5000)) == image.Task ? image.Task.Result : null;
        check("imagem copiada chega ao outro lado", gotImage is not null && gotImage.AsSpan().SequenceEqual(pngSample), gotImage is null ? "não chegou" : $"{gotImage.Length} bytes");

        string copied = Path.Combine(dir, "copiado");
        Directory.CreateDirectory(Path.Combine(copied, "sub pasta"));
        File.WriteAllBytes(Path.Combine(copied, "a.bin"), data);
        File.WriteAllText(Path.Combine(copied, "sub pasta", "b.txt"), "olá");
        string loose = Path.Combine(dir, "solto.txt");
        File.WriteAllText(loose, "arquivo solto");
        foreach (var (name, from, to) in new[] {
            ("visualizador → controlado", (Func<ClipboardContent, Task>)(c => session.SendClipboardAsync(c)), (Action<Action<ClipboardContent>>)(h => host.ClipboardReceived += h)),
            ("controlado → visualizador", c => host.Current!.SendClipboardAsync(c), h => session.ClipboardReceived += h) })
        {
            var files = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            to(content => { if (content.Files is { } list) files.TrySetResult(list); });
            await from(new(Files: [copied, loose]));
            string[]? list = await Task.WhenAny(files.Task, Task.Delay(10000)) == files.Task ? files.Task.Result : null;
            string folder = list?.FirstOrDefault(p => Path.GetFileName(p) == "copiado") ?? "";
            check($"pasta e arquivo copiados chegam ({name})",
                list?.Length == 2 && list.Any(p => File.Exists(p) && File.ReadAllText(p) == "arquivo solto") &&
                File.Exists(Path.Combine(folder, "a.bin")) && File.ReadAllBytes(Path.Combine(folder, "a.bin")).AsSpan().SequenceEqual(data) &&
                File.ReadAllText(Path.Combine(folder, "sub pasta", "b.txt")) == "olá",
                list is null ? "não chegou" : string.Join(" | ", list));
        }

        // 6c. Cópia de pasta grande (1.21.0): mais de 1 GB, andamento, interrupção e falta de espaço.
        await CheckBigCopyAsync(host, session, dir, check);
        // 6d. Cópia oferecida (1.22.0): acima de 1 GB, só vem no Ctrl+V daqui, pelo Windows, mesmo com a conexão caindo.
        await CheckPasteAsync(dir, check);
        await CheckOfferAsync(host, session, dir, check);

        // 7. Encerramento
        await session.DisposeAsync();
        check("sessão termina no computador controlado", await WaitAsync(() => host.Current is null));

        // 7b. Desconexão por falta de uso
        await CheckIdleAsync(host, hostConfig, () => Connect(password), shownScreen, check);

        // 8. Computador autorizado: entra sem senha e sem aceite, e só ele.
        check("entrar com a senha, sem estar salvo, não autoriza", hostConfig.TrustedSnapshot().Length == 0);
        host.AskPermission = _ => Task.FromResult(Permission.Refuse);
        var strangerConfig = AppConfig.Load(Path.Combine(dir, "perfil-estranho"));
        strangerConfig.RelayServer = relay ?? "";
        strangerConfig.KnownHosts.Clear();
        Ticket.GiveTestTicket(strangerConfig, "estranho@autoteste");

        // 1.17.0: um Ponte anterior não manda bilhete da conta e é recusado mesmo com a senha certa, com o aviso de atualizar.
        string legacy = await LegacyViewerRefusedAsync(strangerConfig, target, password, ct);
        check("visualizador de versão anterior (sem conta) é recusado mesmo com a senha", legacy.Contains("Atualize"), legacy);
        await WaitAsync(() => host.Current is null);

        // typed nulo desiste se a senha for pedida, então só entra quem a autorização deixar passar.
        async Task<(bool Entered, bool Paired, string Reason)> Try(AppConfig config, string? typed)
        {
            try
            {
                var attempt = await ViewerSession.ConnectAsync(config, target, () => Task.FromResult(typed), () => Task.FromResult(true), receivedBack, ct);
                bool paired = attempt.Paired;
                await attempt.DisposeAsync();
                await WaitAsync(() => host.Current is null);
                return (true, paired, "");
            }
            catch (PonteException ex) { return (false, false, ex.Message); }
        }

        viewerConfig.SaveComputer(target, "autoteste", true);
        var first = await Try(viewerConfig, password);
        check("computador salvo que entra com a senha fica autorizado", first is { Entered: true, Paired: true } && hostConfig.TrustedSnapshot().Length == 1, first.Reason);

        var direct = await Try(viewerConfig, null);
        check("computador autorizado entra sem senha e sem aceite", direct is { Entered: true, Paired: true }, direct.Reason);

        var stranger = await Try(strangerConfig, "");
        check("outro computador continua precisando de aceite", !stranger.Entered, stranger.Reason);

        check("chave pública alheia sem a chave privada não entra", await ForgedKeyRefusedAsync(strangerConfig, viewerConfig, target, ct));

        hostConfig.RemoveTrusted(hostConfig.TrustedSnapshot().Select(t => t.KeyHash));
        var revoked = await Try(viewerConfig, null);
        check("autorização removida deixa de valer", !revoked.Entered, revoked.Reason);

        host.AskPermission = _ => Task.FromResult(Permission.Always);
        var always = await Try(viewerConfig, "");
        host.AskPermission = _ => Task.FromResult(Permission.Refuse);
        var next = await Try(viewerConfig, null);
        check("\"sempre permitir\" no aceite autoriza as próximas conexões", always is { Entered: true, Paired: true } && next.Entered, always.Reason + next.Reason);
    }

    // Tempo sem uso. Aqui o minuto do controlado dura 1 s, e o uso é soltar a F24 (tecla que nenhum programa usa): o mouse fica parado.
    private static async Task CheckIdleAsync(HostService host, AppConfig hostConfig, Func<Task<ViewerSession>> connect, int screen, Checker check)
    {
        const int F24 = 0x87;
        bool endedIdle = false;
        void Ended(HostSession ended) => endedIdle = ended.EndedIdle;
        HostSession.SecondsPerMinute = 1;
        host.SessionEnded += Ended;
        try
        {
            async Task<(ViewerSession Session, Task<string> Closed, List<string> Notices)> OpenAsync(int hostMinutes, int? viewerSeconds)
            {
                await WaitAsync(() => host.Current is null);
                hostConfig.HostIdleMinutes = hostMinutes;
                endedIdle = false;
                var opened = await connect();
                var closed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                var notices = new List<string>();
                opened.Closed += reason => closed.TrySetResult(reason);
                opened.Notice += text => { lock (notices) notices.Add(text); };
                opened.Start();
                await opened.SendSettingsAsync(screen, 60, idleSeconds: viewerSeconds);
                return (opened, closed.Task, notices);
            }
            static async Task<string?> ClosedWithin(Task<string> closed, int seconds) =>
                await Task.WhenAny(closed, Task.Delay(seconds * 1000)) == closed ? closed.Result : null;

            // O tempo de quem acessa vale primeiro: 3 s, com o computador em "nunca".
            var (mine, mineClosed, notices) = await OpenAsync(0, 3);
            for (int i = 0; i < 4; i++)
            {
                await Task.Delay(1000);
                await mine.SendKeyAsync(F24, true, false);
            }
            await Task.Delay(500);
            check("sessão continua enquanto quem acessa está mexendo", !mineClosed.IsCompleted);
            var watch = Stopwatch.StartNew();
            string? reason = await ClosedWithin(mineClosed, 8);
            double since = watch.Elapsed.TotalSeconds + 0.5;
            string told;
            lock (notices) told = string.Join(" | ", notices);
            check("sem uso, a sessão cai no tempo de quem acessa, mesmo com o computador em \"nunca\"",
                reason?.Contains("falta de uso") == true && since is > 2 and < 5, $"{since:0.0} s depois do último uso: {reason ?? "não caiu"}");
            check("aviso antes de a sessão cair por falta de uso", told.Contains("vai ser encerrada"), told);
            await mine.DisposeAsync();
            check("o computador controlado anota que encerrou por falta de uso", await WaitAsync(() => endedIdle));

            // Sem tempo de quem acessa, vale o do computador: 2 minutos, que aqui são 2 s.
            var (theirs, theirsClosed, _) = await OpenAsync(2, null);
            watch.Restart();
            reason = await ClosedWithin(theirsClosed, 8);
            check("sem tempo escolhido por quem acessa, vale o do computador", reason?.Contains("falta de uso") == true && watch.Elapsed.TotalSeconds < 4.5,
                $"{watch.Elapsed.TotalSeconds:0.0} s: {reason ?? "não caiu"}");
            await theirs.DisposeAsync();

            // "Nunca" de quem acessa também vale primeiro: com o computador em 2 s, a sessão continua.
            var (never, neverClosed, _) = await OpenAsync(2, 0);
            await Task.Delay(4000);
            check("\"nunca\" de quem acessa mantém a sessão, mesmo com tempo no computador", !neverClosed.IsCompleted);
            await never.DisposeAsync();
            await WaitAsync(() => host.Current is null);
        }
        finally
        {
            host.SessionEnded -= Ended;
            HostSession.SecondsPerMinute = 60;
            hostConfig.HostIdleMinutes = 0;
        }
    }

    // Observa, no nível do sistema, o que o controlado injetou ao receber um texto, e retém essas teclas:
    // assim o teste não digita nada no programa que a pessoa estiver usando. Só teclas injetadas são
    // retidas; o que ela digitar de verdade no meio do teste passa normalmente.
    private static async Task<string> CaptureInjectedTextAsync(Func<Task> send)
    {
        var captured = new StringBuilder();
        var hooked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool done = false;
        Native.LowLevelKeyboardProc callback = (code, wParam, lParam) =>
        {
            if (code >= 0)
            {
                var key = Marshal.PtrToStructure<Native.KBDLLHOOKSTRUCT>(lParam);
                char? typed = key.vkCode switch { Native.VK_PACKET => (char)key.scanCode, 0x0D => '\n', 0x09 => '\t', _ => null };
                if ((key.flags & Native.LLKHF_INJECTED) != 0 && typed is { } c)
                {
                    if ((int)wParam is Native.WM_KEYDOWN or Native.WM_SYSKEYDOWN) lock (captured) captured.Append(c);
                    return 1;
                }
            }
            return Native.CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
        };
        // O gancho de teclado só funciona numa thread com fila de mensagens.
        var thread = new Thread(() =>
        {
            IntPtr hook = Native.SetWindowsHookExW(Native.WH_KEYBOARD_LL, callback, Native.GetModuleHandleW(null), 0);
            hooked.TrySetResult(hook != IntPtr.Zero);
            if (hook == IntPtr.Zero) return;
            using var timer = new System.Windows.Forms.Timer { Interval = 50 };
            timer.Tick += (_, _) => { if (Volatile.Read(ref done)) Application.ExitThread(); };
            timer.Start();
            Application.Run();
            Native.UnhookWindowsHookEx(hook);
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        if (!await hooked.Task) return "";
        await send();
        // Espera a digitação parar de chegar.
        for (int quiet = 0, last = -1, i = 0; i < 60 && quiet < 6; i++)
        {
            await Task.Delay(50);
            int now;
            lock (captured) now = captured.Length;
            quiet = now == last && now > 0 ? quiet + 1 : 0;
            last = now;
        }
        Volatile.Write(ref done, true);
        thread.Join(2000);
        GC.KeepAlive(callback);
        lock (captured) return captured.ToString();
    }

    private static string QrHash(bool[,] modules)
    {
        var bits = new StringBuilder(modules.Length);
        foreach (bool m in modules) bits.Append(m ? '1' : '0');
        return Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(bits.ToString()))).ToLowerInvariant();
    }

    // O aplicativo para Android pelo caminho de verdade: baixado do servidor, conferido (tamanho, resumo e
    // chave que o assinou) e entregue pelo servidor da rede local, como o celular o recebe.
    private static async Task CheckAndroidAppAsync(AppConfig config, Checker check)
    {
        AndroidApp.Package package;
        try
        {
            package = await AndroidApp.DownloadAsync(config, CancellationToken.None);
        }
        catch (PonteException ex)
        {
            check("aplicativo para Android baixado do servidor e assinado pela chave do Ponte", false, ex.Message);
            return;
        }
        check("aplicativo para Android baixado do servidor e assinado pela chave do Ponte", true, $"versão {package.Version}, {package.Apk.Length / 1024} KB");

        using var server = new ApkServer(package);
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        try
        {
            byte[] served = await http.GetByteArrayAsync($"http://127.0.0.1:{server.Port}/Ponte.apk");
            string page = await http.GetStringAsync($"http://127.0.0.1:{server.Port}/");
            check("o celular baixa o aplicativo pela rede local", served.AsSpan().SequenceEqual(package.Apk) && page.Contains("href=\"/Ponte.apk\""),
                $"porta {server.Port}, {served.Length / 1024} KB entregues");
        }
        catch (HttpRequestException ex)
        {
            check("o celular baixa o aplicativo pela rede local", false, ex.Message);
        }
    }

    // Abre uma janela de teste por cima de tudo, aperta o botão na barra de título dela pela sessão, move
    // em passos e solta, como faz quem arrasta pelo celular ou pelo outro computador. Devolve se a janela
    // andou exatamente o que o mouse andou, sem maximizar. Com tapFirst, antes vem um clique no mesmo
    // ponto, como no "tocar duas vezes e arrastar" do celular, e o botão desce nudge pixels adiante, na
    // direção do arraste.
    private static async Task<(bool? Moved, string Detail)> DragTestWindowAsync(ViewerSession session, Rectangle primary, bool tapFirst = false, int nudge = 0)
    {
        var shown = new TaskCompletionSource<Form>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            using var form = new Form
            {
                Text = "Ponte - teste de arrastar", StartPosition = FormStartPosition.Manual, TopMost = true, ShowInTaskbar = false,
                Bounds = new Rectangle(primary.X + 120, primary.Y + 120, 420, 180), Icon = Ui.MakeIcon(),
            };
            form.Shown += (_, _) => shown.TrySetResult(form);
            Application.Run(form);
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        var window = await shown.Task;
        // A janela de teste tem de ficar em primeiro plano: com uma janela de administrador na frente (o ERP, por
        // exemplo), o Windows descarta o mouse em silêncio e o teste não teria o que medir.
        window.Invoke(() => { window.Activate(); window.BringToFront(); });
        await Task.Delay(300);
        if (Elevation.ForegroundOutOfReach())
        {
            window.BeginInvoke(window.Close);
            thread.Join(2000);
            return (null, "uma janela de administrador está em primeiro plano e o Windows não deixa mexer nela");
        }

        var (start, clientTop) = window.Invoke(() => (window.Bounds, window.RectangleToScreen(window.ClientRectangle).Top));
        // Meio da barra de título, longe dos botões de minimizar e fechar.
        var grab = new Point(start.X + 80, (start.Y + clientTop) / 2);
        const int moveX = 150, moveY = 80;
        int Nx(int x) => (int)Math.Round((x - primary.X) * 65535.0 / (primary.Width - 1));
        int Ny(int y) => (int)Math.Round((y - primary.Y) * 65535.0 / (primary.Height - 1));

        await session.SendMouseAsync(Nx(grab.X), Ny(grab.Y), 0, 0);
        await Task.Delay(150);
        if (tapFirst)
        {
            await session.SendMouseAsync(Nx(grab.X), Ny(grab.Y), 1, 0);
            await session.SendMouseAsync(Nx(grab.X), Ny(grab.Y), 2, 0);
            await Task.Delay(120);
        }
        double length = Math.Sqrt(moveX * moveX + moveY * moveY);
        var press = new Point(grab.X + (int)Math.Round(nudge * moveX / length), grab.Y + (int)Math.Round(nudge * moveY / length));
        await session.SendMouseAsync(Nx(press.X), Ny(press.Y), 1, 0);
        await Task.Delay(tapFirst ? 60 : 150);
        for (int i = 1; i <= 10; i++)
        {
            await session.SendMouseAsync(Nx(press.X + moveX * i / 10), Ny(press.Y + moveY * i / 10), 0, 0);
            await Task.Delay(40);
        }
        await session.SendMouseAsync(Nx(press.X + moveX), Ny(press.Y + moveY), 2, 0);
        await Task.Delay(400);
        bool blocked = Elevation.ForegroundOutOfReach();

        var (end, state) = window.Invoke(() => (window.Bounds, window.WindowState));
        window.BeginInvoke(window.Close);
        thread.Join(2000);
        int dx = end.X - start.X, dy = end.Y - start.Y;
        if (blocked && dx == 0 && dy == 0) return (null, "uma janela de administrador tomou o primeiro plano durante o arraste");
        if (state == FormWindowState.Maximized) return (false, "a janela foi maximizada (o Windows entendeu clique duplo)");
        return (Math.Abs(dx - moveX) <= 2 && Math.Abs(dy - moveY) <= 2, $"a janela andou {dx},{dy}; o mouse andou {moveX},{moveY}");
    }

    // Até a 1.1 o visualizador não mandava chave nem assinatura: tem de continuar entrando pela senha, sem ficar autorizado.
    private static async Task<string> LegacyViewerRefusedAsync(AppConfig config, string target, string password, CancellationToken ct)
    {
        var (ssl, remote) = await Transport.ConnectAsync(config, target, ct);
        await using var channel = new Channel(ssl);
        await channel.SendAsync(Msg.Hello, """{"Name":"antigo","User":"antigo","Version":"1.0"}"""u8.ToArray(), ct);
        var challenge = await channel.ExpectAsync<ChallengeMsg>(Msg.Challenge, ct);
        byte[] verifier = Security.DeriveVerifier(password, Convert.FromBase64String(challenge.Salt), challenge.Iterations);
        string proof = Convert.ToBase64String(Security.Proof(verifier, Convert.FromBase64String(challenge.Nonce), Security.CertificateHash(remote)));
        await channel.SendAsync(Msg.AuthResponse, Encoding.UTF8.GetBytes($$"""{"Proof":"{{proof}}"}"""), ct);
        var result = await channel.ExpectAsync<AuthResultMsg>(Msg.AuthResult, ct);
        return result.Ok ? "entrou" : result.Reason;
    }

    // Apresenta a chave pública e o bilhete da conta de um computador autorizado (os dois passam pela rede), mas assina
    // com outra chave: tem de ser recusado. Copiar o bilhete de alguém não adianta sem a chave privada dele.
    private static async Task<bool> ForgedKeyRefusedAsync(AppConfig attacker, AppConfig victim, string target, CancellationToken ct)
    {
        var (ssl, remote) = await Transport.ConnectAsync(attacker, target, ct);
        await using var channel = new Channel(ssl);
        string victimKey = Convert.ToBase64String(victim.Certificate.PublicKey.ExportSubjectPublicKeyInfo());
        await channel.SendJsonAsync(Msg.Hello, new HelloMsg("falso", "falso", "1.17.0", victimKey, Ticket: victim.Ticket), ct);
        var challenge = await channel.ExpectAsync<ChallengeMsg>(Msg.Challenge, ct);
        string signature = Security.SignPairing(attacker.Certificate, Convert.FromBase64String(challenge.Nonce), Security.CertificateHash(remote));
        await channel.SendJsonAsync(Msg.AuthResponse, new AuthResponseMsg(null, signature, true), ct);
        var result = await channel.ExpectAsync<AuthResultMsg>(Msg.AuthResult, ct);
        // Trusted verdadeiro confirma que o teste passou mesmo pelo caminho do computador autorizado.
        return challenge.Trusted && !result.Ok;
    }

    private static async Task CheckAllScreensAsync(ViewerSession session, Rectangle primary, Checker check)
    {
        // As contas do recorte em arranjos que este computador pode não ter: tela à esquerda da principal (posição
        // negativa), alturas diferentes e três telas. O ponto de cada janela, pelo que o controlado faz com ele
        // (InputInjector.Mouse), tem de virar o pixel exato daquela tela.
        var layouts = new[]
        {
            new[] { new Rectangle(0, 0, 1920, 1080), new Rectangle(1920, 0, 1920, 1080) },
            new[] { new Rectangle(0, 0, 2560, 1440), new Rectangle(-1280, 360, 1280, 1024) },
            new[] { new Rectangle(0, 0, 1920, 1080), new Rectangle(1920, -200, 1080, 1920), new Rectangle(-1366, 312, 1366, 768) },
        };
        var wrong = new List<string>();
        foreach (var layout in layouts)
        {
            var all = layout.Aggregate(Rectangle.Union);
            foreach (var screen in layout)
            {
                // Sem criar um RemoteView: um controle criado nesta linha de execução, que não tem janelas, prende o
                // próximo await (ele tenta voltar para uma fila de mensagens que ninguém lê).
                var view = new Size(screen.Width * 53 / 100, screen.Height * 41 / 100);
                var source = RemoteView.Source(new RectangleF((screen.X - all.X) / (float)all.Width, (screen.Y - all.Y) / (float)all.Height,
                    screen.Width / (float)all.Width, screen.Height / (float)all.Height), all.Width / (double)all.Height, all.Width, all.Height);
                var fit = RemoteView.Fit(view, screen.Width, screen.Height);
                foreach (var (fx, fy) in new[] { (0.0, 0.0), (0.137, 0.211), (0.5, 0.5), (0.999, 0.999) })
                {
                    var local = new Point((int)(view.Width * fx), (int)(view.Height * fy));
                    var (nx, ny) = RemoteView.ToRemote(local, view, all.Width, all.Height, source);
                    int gotX = all.X + (int)Math.Round((double)nx * (all.Width - 1) / 65535), gotY = all.Y + (int)Math.Round((double)ny * (all.Height - 1) / 65535);
                    int wantX = screen.X + Math.Clamp((int)Math.Floor((local.X - fit.X + 0.5) * screen.Width / fit.Width), 0, screen.Width - 1);
                    int wantY = screen.Y + Math.Clamp((int)Math.Floor((local.Y - fit.Y + 0.5) * screen.Height / fit.Height), 0, screen.Height - 1);
                    if (gotX != wantX || gotY != wantY) wrong.Add($"{screen}: pedido {wantX},{wantY}, daria {gotX},{gotY}");
                }
            }
        }
        check("recorte de cada tela acerta o pixel em arranjos de duas e três telas", wrong.Count == 0, string.Join("; ", wrong.Take(4)));

        var here = Screen.AllScreens;
        bool described = session.HostHasAllScreens && session.Screens.Length == here.Length &&
                         session.Screens.All(s => here[s.Index].Bounds == new Rectangle(s.X, s.Y, s.Width, s.Height));
        check("o controlado oferece todas as telas e diz onde cada uma fica", described,
            string.Join("; ", session.Screens.Select(s => $"tela {s.Index + 1}: {s.X},{s.Y} {s.Width}x{s.Height}")), false);

        var whole = SystemInformation.VirtualScreen;
        int shown = Math.Max(0, Array.FindIndex(session.Screens, s => s.Primary));
        await session.SendSettingsAsync(ScreenInfo.All, 60);
        bool wholeImage = await WaitAsync(() => { lock (session.CanvasLock) return session.Canvas is { } c && c.Width == whole.Width && c.Height == whole.Height; });
        string size;
        lock (session.CanvasLock) size = session.Canvas is { } c ? $"{c.Width} x {c.Height}" : "sem imagem";
        check("todas as telas chegam numa imagem só", wholeImage, $"{size}; esperado {whole.Width} x {whole.Height}", false);

        var misses = new List<string>();
        if (wholeImage)
        {
            foreach (var screen in session.Screens)
            {
                // O mesmo recorte que a janela daquela tela faz, com a janela num tamanho qualquer (reduzida).
                var view = new Size(screen.Width * 47 / 100, screen.Height * 61 / 100);
                var source = RemoteView.Source(new RectangleF((screen.X - whole.X) / (float)whole.Width, (screen.Y - whole.Y) / (float)whole.Height,
                    screen.Width / (float)whole.Width, screen.Height / (float)whole.Height), whole.Width / (double)whole.Height, whole.Width, whole.Height);
                if (source != new Rectangle(screen.X - whole.X, screen.Y - whole.Y, screen.Width, screen.Height))
                {
                    misses.Add($"tela {screen.Index + 1}: recorte {source}");
                    continue;
                }
                foreach (var (fx, fy) in new[] { (0.137, 0.211), (0.5, 0.5), (0.903, 0.847) })
                {
                    var local = new Point((int)(view.Width * fx), (int)(view.Height * fy));
                    var sent = RemoteView.ToRemote(local, view, whole.Width, whole.Height, source);
                    var fit = RemoteView.Fit(view, screen.Width, screen.Height);
                    int wantX = screen.X + (int)Math.Floor((local.X - fit.X + 0.5) * screen.Width / fit.Width);
                    int wantY = screen.Y + (int)Math.Floor((local.Y - fit.Y + 0.5) * screen.Height / fit.Height);
                    await session.SendMouseAsync(sent.X, sent.Y, 0, 0);
                    await Task.Delay(120);
                    Native.GetCursorPos(out var landed);
                    if (landed.X != wantX || landed.Y != wantY) misses.Add($"tela {screen.Index + 1}: pedido {wantX},{wantY}, ficou em {landed.X},{landed.Y}");
                }
            }
        }
        check("mouse de cada janela cai no pixel exato da tela dela", wholeImage && misses.Count == 0, string.Join("; ", misses), false);

        await session.SendSettingsAsync(shown, 60);
        bool back = await WaitAsync(() => { lock (session.CanvasLock) return session.Canvas is { } c && c.Width == primary.Width && c.Height == primary.Height; });
        check("volta a mandar uma tela só", back, "", false);
    }

    // Bilhete da conta: a assinatura, o aparelho a que ele está preso e a validade.
    /// <summary>Abre uma janela com uma caixa de texto e um botão e pergunta a <see cref="TextFocus"/> com o foco em cada um.</summary>
    private static (bool? text, bool? button) ProbeTextFocus()
    {
        bool? onText = null, onButton = null;
        static bool AskMta()
        {
            bool answer = false;
            var t = new Thread(() => answer = TextFocus.Focused()) { IsBackground = true };
            t.SetApartmentState(ApartmentState.MTA);
            t.Start();
            t.Join(10000);
            return answer;
        }
        var ui = new Thread(() =>
        {
            using var form = new Form { Text = "Ponte - teste do campo de texto", Width = 420, Height = 160, StartPosition = FormStartPosition.CenterScreen, TopMost = true };
            var box = new TextBox { Left = 12, Top = 12, Width = 300 };
            var button = new Button { Left = 12, Top = 52, Width = 100, Text = "OK" };
            form.Controls.Add(box);
            form.Controls.Add(button);
            form.Shown += async (_, _) =>
            {
                try
                {
                    form.Activate();
                    box.Focus();
                    await Task.Delay(600);
                    if (TextFocus.GetForegroundWindow() == form.Handle)
                    {
                        onText = await Task.Run(AskMta);
                        button.Focus();
                        await Task.Delay(400);
                        onButton = await Task.Run(AskMta);
                    }
                }
                finally { form.Close(); }
            };
            Application.Run(form);
        }) { IsBackground = true };
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        ui.Join(30000);
        return (onText, onButton);
    }

    private static void CheckTickets(AppConfig hostConfig, AppConfig viewerConfig, Checker check)
    {
        string hostHash = Ticket.KeyHashOf(hostConfig), viewerHash = Ticket.KeyHashOf(viewerConfig);
        var problems = new List<string>();
        if (Ticket.Verify(viewerConfig.Ticket, viewerHash, out string why) != "visualizador@autoteste") problems.Add("bilhete bom recusado: " + why);
        if (Ticket.Verify(viewerConfig.Ticket, hostHash, out _) is not null) problems.Add("bilhete aceito em outro aparelho");
        if (Ticket.Verify(Ticket.SignForTest("a@b.c", viewerHash, DateTime.UtcNow.AddMinutes(-1)), viewerHash, out _) is not null) problems.Add("bilhete vencido aceito");
        string good = viewerConfig.Ticket;
        string forged = Ticket.ToBase64Url(System.Text.Encoding.UTF8.GetBytes($"{{\"v\":1,\"e\":\"intruso@x.y\",\"k\":\"{viewerHash}\",\"x\":4102444800}}")) + good[good.IndexOf('.')..];
        if (Ticket.Verify(forged, viewerHash, out _) is not null) problems.Add("bilhete alterado aceito");
        using (var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256))
        {
            byte[] payload = Ticket.FromBase64Url(good[..good.IndexOf('.')]);
            string otherSigner = good[..good.IndexOf('.')] + "." + Ticket.ToBase64Url(stranger.SignData(payload, HashAlgorithmName.SHA256));
            if (Ticket.Verify(otherSigner, viewerHash, out _) is not null) problems.Add("bilhete de outra chave aceito");
        }
        if (Ticket.Verify("", viewerHash, out _) is not null || Ticket.Verify("lixo", viewerHash, out _) is not null) problems.Add("bilhete vazio ou estragado aceito");
        check("bilhete da conta só vale assinado, no aparelho dele e dentro da validade", problems.Count == 0, string.Join("; ", problems));
    }

    private static async Task<bool> WaitAsync(Func<bool> condition, int tenths = 50)
    {
        for (int i = 0; i < tenths && !condition(); i++) await Task.Delay(100);
        return condition();
    }

    private static short[] Tone(double hertz, int amplitude, double seconds)
    {
        var samples = new short[(int)(AudioCodec.Rate * seconds) * AudioCodec.Channels];
        for (int i = 0; i < samples.Length; i += 2)
            samples[i] = samples[i + 1] = (short)(amplitude * Math.Sin(2 * Math.PI * hertz * (i / 2) / AudioCodec.Rate));
        return samples;
    }

    // Os mesmos bytes e as mesmas amostras estão no teste do aplicativo Android (CoreTest): se as duas
    // implementações conferem com este vetor, uma entende o que a outra produz.
    private static bool AdpcmMatchesReference()
    {
        short[] source =
        {
            0, 0, 1000, -1000, 5000, -3000, 12000, -9000, 32767, -32768, 20000, -20000,
            3000, 2500, -4000, 7000, -15000, 15000, -32768, 32767, -100, 100, 0, 0,
        };
        short[] decoded =
        {
            0, 0, 11, -11, 41, -41, 104, -104, 240, -240, 533, -533,
            1164, 98, -193, 1455, -3103, 4365, -9339, 10601, 467, 795, -838, -510,
        };
        const string encoded = "020280BB0000000000000000000000F7F7F7F7F7777F7F7FD588";
        byte[] payload = AudioCodec.Encode(source, 48000, false, new AudioCodec.State[AudioCodec.Channels]);
        bool first = Convert.ToHexString(payload) == encoded &&
                     AudioCodec.Decode(payload, out int rate, out int channels) is { } back && back.AsSpan().SequenceEqual(decoded) && rate == 48000 && channels == 2;
        // Um pedaço do meio de uma sessão: o estado de cada canal vem na mensagem, e não parte do zero.
        bool second = AudioCodec.Decode(Convert.FromHexString("020244AC00002EFB280029094D008784"), out rate, out _) is { } middle &&
                      middle.AsSpan().SequenceEqual(new short[] { -603, 910, 211, -395 }) && rate == 44100;
        return first && second;
    }

    // Comprime e descomprime meio segundo de som em pedaços de 20 ms, como na sessão, e mede quanto se perdeu.
    private static bool AdpcmKeepsSound(out string detail)
    {
        short[] original = Tone(440, 9000, 0.5);
        for (int i = 0; i < original.Length; i += 2)
            original[i + 1] = (short)(original[i + 1] / 2 + 3000 * Math.Sin(2 * Math.PI * 1500 * (i / 2) / AudioCodec.Rate));
        var state = new AudioCodec.State[AudioCodec.Channels];
        int chunk = AudioCodec.Rate / 50 * AudioCodec.Channels, bytes = 0;
        double signal = 0, noise = 0;
        for (int at = 0; at + chunk <= original.Length; at += chunk)
        {
            byte[] payload = AudioCodec.Encode(original.AsSpan(at, chunk), AudioCodec.Rate, false, state);
            bytes += payload.Length;
            if (AudioCodec.Decode(payload, out int rate, out int channels) is not { } back || back.Length != chunk || rate != AudioCodec.Rate || channels != AudioCodec.Channels)
            {
                detail = "o pedaço não voltou inteiro";
                return false;
            }
            for (int i = 0; i < chunk; i++)
            {
                signal += (double)original[at + i] * original[at + i];
                noise += (double)(original[at + i] - back[i]) * (original[at + i] - back[i]);
            }
        }
        byte[] exact = AudioCodec.Encode(original.AsSpan(0, chunk), AudioCodec.Rate, true, state);
        bool lossless = AudioCodec.Decode(exact, out _, out _) is { } same && same.AsSpan().SequenceEqual(original.AsSpan(0, chunk));
        double ratio = 10 * Math.Log10(signal / Math.Max(1, noise));
        detail = $"sinal/ruído de {ratio:0} dB a {bytes * 8 * 2 / 1000} kbit/s; sem compressão {(lossless ? "volta idêntico" : "NÃO volta idêntico")}";
        return ratio >= 25 && lossless;
    }
}
