namespace mPdf.App.Services.DigitalizacaoRapida;

/// Digitalizar (Tarefa 6): argumentos de linha de comando do modo rápido (em qualquer posição, sem diferenciar
/// maiúsculas). Decisões PURAS — o App.OnStartup (não testável headless) só executa o que estas funções decidem.
///  - `--bandeja`: o Run do HKCU ("Iniciar com o Windows") — sobe escondido, só com o ícone.
///  - `--digitalizar`: faz uma Digitalização rápida (útil num atalho de área de trabalho).
///  - `-ToastActivated`: o Windows relançou o exe por um clique num toast com o app fechado.
///  - `--limpar-notificacoes`: chamado pela desinstalação (apaga o registro do toast e o valor do Run) e sai.
public sealed record ArgumentosDeInicio(bool Bandeja, bool Digitalizar, bool ToastAtivado, bool LimparNotificacoes)
{
    public const string ArgBandeja = InicializacaoComWindows.ArgumentoBandeja;
    public const string ArgDigitalizar = "--digitalizar";
    public const string ArgToast = "-ToastActivated";
    public const string ArgLimpar = "--limpar-notificacoes";

    public static ArgumentosDeInicio Ler(IReadOnlyList<string> args)
    {
        bool Tem(string a) => args.Any(x => string.Equals(x?.Trim(), a, StringComparison.OrdinalIgnoreCase));
        return new(Tem(ArgBandeja), Tem(ArgDigitalizar), Tem(ArgToast), Tem(ArgLimpar));
    }

    /// Linha a encaminhar à instância primária quando esta é secundária e não há arquivo/comando a encaminhar.
    /// Sem argumento nenhum = `?mostrar|` (a primária pode estar escondida no ícone: abrir o mPDF de novo mostra a janela).
    public string LinhaParaPrimaria =>
        Digitalizar ? ProtocoloInstanciaUnica.MontarLinha(VerboInstancia.Digitalizar)
        : Bandeja ? ProtocoloInstanciaUnica.MontarLinha(VerboInstancia.Bandeja)
        : ProtocoloInstanciaUnica.MontarLinha(VerboInstancia.Mostrar);
}

/// O que fazer com um clique num toast (botão ou corpo). "Abrir arquivo" passa pela instância única (caminho puro,
/// o MESMO protocolo de abrir um .pdf pelo Explorer); "Abrir pasta" só precisa do Explorer e nunca abre o mPDF.
public static class RoteadorDeAtivacaoDoToast
{
    public sealed record Decisao(string? LinhaParaPrimaria, string? PastaParaMostrar);

    public static Decisao Decidir(string? argumentos)
    {
        var (acao, caminho) = ArgumentosDoToast.Ler(argumentos);
        return acao switch
        {
            AcaoDoToast.AbrirArquivo => new(caminho, null),
            AcaoDoToast.AbrirPasta => new(null, caminho),
            _ => new(null, null),
        };
    }

    /// Argumentos do Explorer para abrir a pasta com o arquivo selecionado (`/select,"C:\…\x.pdf"`).
    public static string ArgumentosDoExplorer(string caminhoDoArquivo) => $"/select,\"{caminhoDoArquivo}\"";
}

/// Fechar a janela principal com a bandeja ligada (decisão registrada no relatório da Tarefa 6, conforme aprovado:
/// "Iniciar com o Windows" liga o ícone residente). Com a opção LIGADA, fechar a janela pergunta pelos documentos não
/// salvos como sempre, fecha as abas e ESCONDE a janela — o mPDF continua no ícone (como no login). Com a opção
/// DESLIGADA, o ícone aparece só enquanto o mPDF está aberto e fechar a janela encerra o app normalmente.
/// "Sair" no menu do ícone encerra de verdade nos dois casos. Lido ao vivo (a opção pode mudar com o app aberto).
/// Revisão final I8: SEM ícone (Shell_NotifyIcon falhou no login, área de notificação oculta por política) nunca esconde
/// — um mPDF escondido sem ícone é um processo invisível e inalcançável, segurando o farol do instalador e o atalho.
public static class PoliticaDaBandeja
{
    public static bool EsconderAoFechar(ConfigRapida config, bool temIcone) => temIcone && config.IniciarComWindows;

    /// `--bandeja`/`--digitalizar` sobem escondidos só com o ícone de pé e sem arquivo/comando a abrir.
    public static bool IniciarEscondida(ArgumentosDeInicio inicio, bool temArquivoOuComando, bool temIcone) =>
        (inicio.Bandeja || inicio.Digitalizar) && !temArquivoOuComando && temIcone;
}
