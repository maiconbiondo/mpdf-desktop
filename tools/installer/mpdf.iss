; mPDF - Script do instalador (Inno Setup 6)
;
; A partir da v1.1, o instalador tambem registra o mPDF como opcao para abrir arquivos
; .pdf (task "fileassoc", marcada por padrao - ver secao [Registry] abaixo), e a senha
; do instalador (Password=+Encryption=yes) e OPCIONAL: o projeto passou a ser distribuido
; como codigo aberto (AGPL-3.0), entao a senha deixou de ser mecanismo de contencao -
; ela continua disponivel apenas para quem quiser proteger o payload por outro motivo.
;
; Quando fornecida, a senha chega via parametro de linha de comando
; (/DInstallPassword=...), passado pelo tools/installer/build-installer.ps1 (parametro
; -Password, tambem opcional). Rodar o ISCC diretamente (sem passar pelo
; build-installer.ps1) tambem funciona: se /DInstallPassword for omitido, o instalador
; sai sem senha; se for passado vazio (ou so espacos), a guarda #if abaixo recusa
; compilar, com uma mensagem explicando o motivo.
;
; Parametros (via /D):
;   MyAppVersion    - OBRIGATORIO. Versao do produto, extraida do <Version> de
;                      mPdf.App.csproj (fonte UNICA — nao duplicar o numero aqui).
;   PublishDir      - OBRIGATORIO. Pasta gerada por `dotnet publish ... --self-contained
;                      true` (contem mPdf.App.exe, pdfium.dll nativo, e o resto da runtime).
;   InstallPassword - OPCIONAL. Senha do instalador. Omitido -> instalador sem senha.
;                      Fornecido vazio ou so espacos -> erro de compilacao (guarda abaixo).
;
; Exemplos de chamada manual (normalmente feita por build-installer.ps1):
;   iscc.exe /DMyAppVersion=1.1.0 /DPublishDir=C:\...\publish mpdf.iss                          (sem senha)
;   iscc.exe /DMyAppVersion=1.1.0 /DInstallPassword=xxxx /DPublishDir=C:\...\publish mpdf.iss    (com senha)

#ifndef MyAppVersion
  #error "MyAppVersion nao definido. Use /DMyAppVersion=<versao> (build-installer.ps1 faz isso automaticamente)."
#endif

#ifndef PublishDir
  #error "PublishDir nao definido. Use /DPublishDir=<pasta de publish> (build-installer.ps1 faz isso automaticamente)."
#endif

; InstallPassword agora e OPCIONAL (ver cabecalho). Quando fornecido (#ifdef), ainda
; precisa ser uma senha real - nao vazia, nao so espacos. Trim() e funcao nativa do ISPP
; (verificada com um .iss de teste antes de usar aqui) e cobre nao so "" literal, mas
; tambem uma senha so de espacos (" ") - sem o Trim, esse caso escaparia desta guarda e
; cairia no erro generico do proprio Inno la na frente, sem a mensagem pt-BR explicando
; o motivo.
#ifdef InstallPassword
  #if Trim(InstallPassword) == ""
    #error "InstallPassword foi fornecido vazio (ou so espacos), o que nao e permitido. Omita /DInstallPassword para gerar o instalador sem senha, ou forneca uma senha real (nao vazia)."
  #endif
#endif

#define MyAppName "mPDF"
#define MyAppPublisher "Projeto mPDF"
#define MyAppExeName "mPdf.App.exe"

[Setup]
; GUID fixo do produto mPDF - mantem identidade entre versoes para permitir
; upgrade/desinstalacao corretos. NAO gerar um novo a cada build.
AppId={{C267C7BD-85F1-449C-8B1D-69DA6013BC8D}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppVerName={#MyAppName} {#MyAppVersion}
DefaultDirName={autopf}\mPDF
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
; Assistente enxuto: tira a tela de boas-vindas e a tela "pronto para instalar" - o
; instalador de nova instalacao vai direto de [escolher pasta] -> instalar -> concluir.
; A pagina de DIRETORIO continua ATIVA de proposito (NAO ha DisableDirPage) - o usuario
; escolhe onde instalar. A instalacao silenciosa (/VERYSILENT) ja ignorava todas essas
; paginas de qualquer forma - nao ha mudanca de comportamento no caminho silencioso.
DisableWelcomePage=yes
DisableReadyPage=yes
UninstallDisplayIcon={app}\{#MyAppExeName}
OutputDir=Output
OutputBaseFilename=mPDF-Setup-{#MyAppVersion}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
SetupIconFile=..\..\src\mPdf.App\Assets\mpdf.ico
; Imagens on-brand do assistente (fundo escuro #161826 + logo mPDF) - geradas por
; gerar-imagens-wizard.ps1 e commitadas junto (o build nao depende de rodar o gerador).
; Tamanhos classicos do Inno: banner grande 164x314, icone pequeno 55x58.
WizardImageFile=wizard-banner.bmp
WizardSmallImageFile=wizard-small.bmp
; Instalacao para todo o computador (nao por usuario) - maquinas da organizacao.
PrivilegesRequired=admin
#ifdef InstallPassword
; Senha + criptografia do payload - OPCIONAL (ver cabecalho). So aparece no instalador
; quando /DInstallPassword foi fornecido no build.
Password={#InstallPassword}
Encryption=yes
#endif
; Revisao final (Minor 19): o app e net10.0-windows10.0.19041.0 (SupportedOSPlatformVersion 10.0.19041.0, WinRT da
; camera/scanner) - o Windows 10 2004 e o minimo. Um LTSC 2019 (17763) recebe a mensagem do Inno em vez de instalar
; um app nao testado ali. Teste estrutural casa com o csproj.
MinVersion=10.0.19041
; Publish self-contained win-x64 - so roda em Windows x64.
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
; Pagina de avisos (o que o mPDF faz + licenca AGPL do iText e afins) antes da instalacao.
InfoBeforeFile=..\..\docs\licencas\AVISO-mPDF.txt
; Registra alteracoes de associacao de arquivo (task "fileassoc", secao [Registry]
; abaixo) - avisa o Windows/Explorer para atualizar o icon cache pos-instalacao.
ChangesAssociations=yes

; --- Plano 18 (Task 2): atualizacao SILENCIOSA + relaunch ---------------------------------------------
; Revisao final C1: SEM a diretiva AppMutex=. O farol Global\mPDF-Update-Mutex-C267C7BD (constante
; SingleInstanceNames.UpdateAppMutexName do app) e conferido pelo [Code] abaixo (InitializeSetup e
; InitializeUninstall), DEPOIS de pedir a toda instancia do mPDF (qualquer sessao) que saia pelo evento global
; Global\mPDF-Encerrar-Para-Atualizar-C267C7BD e esperar o farol sumir. Motivo: com "Iniciar com o Windows" o
; mPDF mora escondido no icone da bandeja e segurava o farol para sempre - a checagem do AppMutex= cancelava a
; atualizacao/desinstalacao silenciosa (a caixa suprimida responde Cancelar). A ajuda do Inno nao diz se a checagem
; do AppMutex= roda antes ou depois do InitializeSetup; fazendo a checagem toda no [Code], a ordem nao importa.
; Testes estruturais (SilentUpdateInstallerTests) gravam os dois nomes contra as constantes do app.
CloseApplications=yes
; RestartApplications=no: o relaunch do app e feito pela secao [Run] abaixo (runasoriginaluser, des-
; elevado), NAO pelo mecanismo de Restart Manager do Inno (que reabriria elevado, como o instalador).
RestartApplications=no

[Languages]
Name: "brazilianportuguese"; MessagesFile: "compiler:Languages\BrazilianPortuguese.isl"

[Tasks]
Name: "desktopicon"; Description: "Criar um atalho na Area de Trabalho"; GroupDescription: "Atalhos adicionais:"; Flags: unchecked
Name: "fileassoc"; Description: "Registrar o mPDF como opção para abrir arquivos PDF"; GroupDescription: "Associação de arquivos:"
; Plano 24: pre-visualizacao de PDF no painel do Explorer (preview handler COM). Marcada por padrao,
; desmarcavel. SUBSTITUI o preview handler de PDF de outros apps (Adobe/Edge) enquanto marcada -
; e o comportamento desejado (ver mPDF no painel). Desinstalar remove o registro.
Name: "previewhandler"; Description: "Pré-visualizar PDFs no painel de visualização do Explorer"; GroupDescription: "Integração com o Windows:"
; Task 3 (impressao pelo menu de contexto): registra os verbos classicos "Imprimir com mPDF" e
; "Impressao avancada (mPDF)" no menu de botao direito de qualquer .pdf. Marcada por padrao,
; desmarcavel. Ver bloco [Registry] abaixo (SystemFileAssociations\.pdf\shell).
Name: "contextprint"; Description: "Adicionar ""Imprimir com mPDF"" ao menu do botão direito em arquivos PDF"; GroupDescription: "Integração com o Windows:"
; Abrir imagens e textos (Task 6, plano 2026-10-17): verbo classico "Converter em PDF com mPDF" no menu do
; botao direito das imagens e textos que o mPDF converte (ver bloco [Registry] "converterpdf" abaixo). Marcada
; por padrao, desmarcavel. NAO torna o mPDF padrao nem o poe em "Abrir com" desses tipos.
Name: "converterpdf"; Description: "Adicionar ""Converter em PDF com mPDF"" ao menu do botão direito em imagens e textos"; GroupDescription: "Integração com o Windows:"
; v2.22.0 (navegadores): politicas de maquina que fazem Chrome/Edge/Firefox/Brave BAIXAREM o PDF e o entregarem ao leitor
; padrao do Windows (a pessoa ainda escolhe o mPDF como padrao uma vez - o Windows nao deixa programa nenhum se declarar
; padrao). DESMARCADA por padrao desde a v2.22.1: no uso real, em varios sites e preferivel o leitor do proprio
; navegador; quem quiser liga em Configuracoes ou pelo RMM (`--navegadores=ligar`). Numa atualizacao o Inno mantem a
; escolha da instalacao anterior (UsePreviousTasks); de uma versao sem a task, vale o padrao (desmarcada). Quem aplica e o
; proprio exe (secao [Run] abaixo), nao o [Registry]: so ele sabe a regra de posse (nao sobrescrever politica de outro
; administrador) e a marca de "desligado pelo usuario".
; Depende da task fileassoc (ver o [Run]): marcar so "navegadores" nao aplica nada.
Name: "navegadores"; Description: "Abrir PDFs clicados no navegador com o mPDF (Chrome, Edge, Firefox, Brave)"; GroupDescription: "Integração com o Windows:"; Flags: unchecked

[Files]
; Publicacao self-contained completa (mPdf.App.exe + runtime .NET + pdfium.dll nativo).
; Excludes "*.pdb": os simbolos de depuracao nao sao necessarios ao usuario final,
; reduzem tamanho e superficie, e sao os arquivos que mais carregam caminhos de build
; embutidos (mesmo com o PathMap em Directory.Build.props, ficam de fora por garantia).
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "*.pdb"
; Textos de licenca de terceiros (AGPL/MIT/BSD/Apache/OFL) + aviso do mPDF, para consulta pos-instalacao.
Source: "..\..\docs\licencas\*"; DestDir: "{app}\licencas"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\{cm:UninstallProgram,{#MyAppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
; Associacao opcional de .pdf com o mPDF (task "fileassoc", marcada por padrao). Tudo
; abaixo so e escrito quando essa task esta marcada - se o usuario desmarcar na tela de
; tarefas, nenhuma chave/valor desta secao e criado. Isto REGISTRA o mPDF como uma opcao
; em "Abrir com" / "Aplicativos padrao" - NAO forca o mPDF como o app padrao de .pdf
; (essa escolha continua sendo do usuario, via Configuracoes do Windows).

; ProgID proprio do mPDF - identifica o "tipo de documento" que o mPDF sabe abrir.
Root: HKLM; Subkey: "Software\Classes\mPDF.Document"; ValueType: string; ValueName: ""; ValueData: "Documento PDF (mPDF)"; Flags: uninsdeletekey; Tasks: fileassoc
Root: HKLM; Subkey: "Software\Classes\mPDF.Document"; ValueType: string; ValueName: "FriendlyTypeName"; ValueData: "Documento PDF (mPDF)"; Tasks: fileassoc
Root: HKLM; Subkey: "Software\Classes\mPDF.Document\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: "{app}\{#MyAppExeName},0"; Tasks: fileassoc
Root: HKLM; Subkey: "Software\Classes\mPDF.Document\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Tasks: fileassoc

; Adiciona o mPDF.Document a lista de ProgIDs alternativos do .pdf (convencao
; OpenWithProgids do Windows) - e assim que o mPDF aparece no menu "Abrir com" do
; Explorer para arquivos .pdf. So o VALOR proprio (mPDF.Document) e apagado no
; desinstalador - a chave .pdf\OpenWithProgids em si e de outros aplicativos tambem, e
; NUNCA e tocada ou removida por este instalador.
Root: HKLM; Subkey: "Software\Classes\.pdf\OpenWithProgids"; ValueType: string; ValueName: "mPDF.Document"; ValueData: ""; Flags: uninsdeletevalue; Tasks: fileassoc

; Capabilities do mPDF - e o que faz o mPDF aparecer em Configuracoes > Aplicativos
; padrao do Windows (ao lado do Adobe Reader e outros leitores de PDF instalados). A
; chave Software\mPDF inteira (Capabilities + FileAssociations) e removida no
; desinstalador - e exclusiva do mPDF, nenhum outro aplicativo escreve nela.
Root: HKLM; Subkey: "Software\mPDF"; Flags: uninsdeletekey; Tasks: fileassoc
Root: HKLM; Subkey: "Software\mPDF\Capabilities"; ValueType: string; ValueName: "ApplicationName"; ValueData: "mPDF"; Tasks: fileassoc
Root: HKLM; Subkey: "Software\mPDF\Capabilities"; ValueType: string; ValueName: "ApplicationDescription"; ValueData: "Visualizador e assinador de PDF"; Tasks: fileassoc
Root: HKLM; Subkey: "Software\mPDF\Capabilities\FileAssociations"; ValueType: string; ValueName: ".pdf"; ValueData: "mPDF.Document"; Tasks: fileassoc

; Registra o mPDF na lista central de aplicativos do Windows (RegisteredApplications)
; apontando para as Capabilities acima - passo final para o mPDF aparecer em
; Configuracoes > Aplicativos padrao. Essa chave e compartilhada por TODOS os
; aplicativos instalados na maquina - so o VALOR proprio (mPDF) e apagado no
; desinstalador, a chave RegisteredApplications e os valores de outros aplicativos
; NUNCA sao tocados.
Root: HKLM; Subkey: "Software\RegisteredApplications"; ValueType: string; ValueName: "mPDF"; ValueData: "Software\mPDF\Capabilities"; Flags: uninsdeletevalue; Tasks: fileassoc

; ---------------------------------------------------------------------------
; Plano 24 (2a abordagem): PREVIEW HANDLER (task "previewhandler"). Registra o servidor COM como o
; preview handler de .pdf. O handler e uma DLL NATIVE AOT (mPdf.PreviewHandler.Aot.dll) - codigo nativo,
; SEM CoreCLR. A 1a abordagem (comhost .NET framework-dependent) PENDURAVA o Explorer dentro do prevhost
; sandboxed de baixa integridade (limitacao conhecida do .NET Core em shell extensions) - a versao AOT
; resolve isso e NAO exige o runtime .NET na maquina (a DLL exporta ela mesma DllGetClassObject). O
; InprocServer32 aponta direto pra DLL nativa (ThreadingModel=Apartment).
; AppID = a AppID do surrogate "prevhost" 64-BIT do Windows ({6d2b5079-...} = System32\prevhost.exe,
; "Preview Handler Surrogate Host", ja registrada pelo sistema com DllSurrogate) -> o handler roda
; ISOLADO no prevhost.exe 64-bit, nunca no Explorer. CRITICO: NAO usar {534A1E02-...} = o surrogate
; 32-BIT (SysWOW64\prevhost.exe); ele NAO consegue carregar nossa DLL x64 e o Explorer mostra
; "este arquivo nao pode ser visualizado" (REGDB_E_CLASSNOTREG 0x80040154 na ativacao do surrogate).
; CLSID do handler = {9A675AC7-E3B9-492B-A94C-9669CAD164BF} (PdfPreviewHandler.Clsid).
; Registro na view 64-bit (ArchitecturesInstallIn64BitMode) - o handler e x64, o prevhost 64-bit.
Root: HKLM; Subkey: "Software\Classes\CLSID\{{9A675AC7-E3B9-492B-A94C-9669CAD164BF}"; ValueType: string; ValueName: ""; ValueData: "mPDF - Pré-visualização de PDF"; Flags: uninsdeletekey; Tasks: previewhandler
Root: HKLM; Subkey: "Software\Classes\CLSID\{{9A675AC7-E3B9-492B-A94C-9669CAD164BF}"; ValueType: string; ValueName: "AppID"; ValueData: "{{6d2b5079-2f0b-48dd-ab7f-97cec514d30b}"; Tasks: previewhandler
Root: HKLM; Subkey: "Software\Classes\CLSID\{{9A675AC7-E3B9-492B-A94C-9669CAD164BF}\InprocServer32"; ValueType: string; ValueName: ""; ValueData: "{app}\previewhandler\mPdf.PreviewHandler.Aot.dll"; Tasks: previewhandler
; ThreadingModel = Apartment (STA): preview handlers criam janela e bombeiam mensagens (exigem STA).
; (Na 1a abordagem, "Both" ainda deixava o prevhost hospedar no MTA e corrompia a leitura do IStream;
; mantemos Apartment por corretude.)
Root: HKLM; Subkey: "Software\Classes\CLSID\{{9A675AC7-E3B9-492B-A94C-9669CAD164BF}\InprocServer32"; ValueType: string; ValueName: "ThreadingModel"; ValueData: "Apartment"; Tasks: previewhandler
; Lista central de preview handlers do Windows - valor proprio ({clsid}) apagado no desinstalador.
Root: HKLM; Subkey: "Software\Microsoft\Windows\CurrentVersion\PreviewHandlers"; ValueType: string; ValueName: "{{9A675AC7-E3B9-492B-A94C-9669CAD164BF}"; ValueData: "mPDF - Pré-visualização de PDF"; Flags: uninsdeletevalue; Tasks: previewhandler
; Slot IPreviewHandler ({8895b1c6-...}) da extensao .pdf -> nosso CLSID. Vale pra TODOS os .pdf
; (independe do app padrao). uninsdeletekey remove no desinstalador.
Root: HKLM; Subkey: "Software\Classes\.pdf\shellex\{{8895B1C6-B41F-4C1C-A562-0D564250836F}"; ValueType: string; ValueName: ""; ValueData: "{{9A675AC7-E3B9-492B-A94C-9669CAD164BF}"; Flags: uninsdeletekey; Tasks: previewhandler

; ---------------------------------------------------------------------------
; Task 3 (impressao pelo menu de contexto, task "contextprint"): dois verbos classicos sob
; SystemFileAssociations\.pdf\shell - vale pra TODO .pdf, independente do leitor padrao (mesma
; logica do preview handler acima, NAO da associacao "fileassoc": nao precisa o mPDF ser o app
; padrao pra esses itens aparecerem no menu de botao direito). "Imprimir com mPDF" chama o app com
; /print (impressao silenciosa - ver ImpressaoContextoService); "Impressao avancada (mPDF)" chama
; com /printadv (abre o dialogo avancado de impressao). uninsdeletekey SO na chave raiz de cada
; verbo (mPDFImprimir / mPDFImprimirAvancado) - remover a raiz no desinstalador leva a subchave
; \command junto, entao ela nao repete a flag.
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.pdf\shell\mPDFImprimir"; ValueType: string; ValueName: "MUIVerb"; ValueData: "Imprimir com mPDF"; Flags: uninsdeletekey; Tasks: contextprint
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.pdf\shell\mPDFImprimir"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\{#MyAppExeName},0"; Tasks: contextprint
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.pdf\shell\mPDFImprimir\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" /print ""%1"""; Tasks: contextprint
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.pdf\shell\mPDFImprimirAvancado"; ValueType: string; ValueName: "MUIVerb"; ValueData: "Impressão avançada (mPDF)"; Flags: uninsdeletekey; Tasks: contextprint
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.pdf\shell\mPDFImprimirAvancado"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\{#MyAppExeName},0"; Tasks: contextprint
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.pdf\shell\mPDFImprimirAvancado\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" /printadv ""%1"""; Tasks: contextprint

; ---------------------------------------------------------------------------
; Abrir imagens e textos (Task 6, plano 2026-10-17; task "converterpdf"): verbo classico "Converter em PDF com
; mPDF" sob SystemFileAssociations\.<ext>\shell - vale para todo arquivo daquela extensao, independente do app
; padrao (mesma logica do "contextprint" acima). O comando so passa o arquivo ("%1"): o app classifica pela
; extensao (ImportacaoDeArquivos, a MESMA tabela de Abrir/Arrastar/Juntar) e abre o PDF convertido numa aba nova,
; limpa; o original nunca e tocado. A lista de extensoes abaixo e guardada por InstaladorConverterPdfTests, que a
; deriva de ImportacaoDeArquivos.ExtensoesConvertiveis - tipo novo no classificador sem verbo aqui = teste vermelho.
; NAO escreve nada em Software\Classes\.<ext> (nem OpenWithProgids, nem ProgID): nao vira padrao nem "Abrir com".
; .jpg/.jpeg/.png: nao havia nenhum verbo do mPDF para eles antes (so a conversao ao abrir pelo app) - entram aqui.
; Varios arquivos selecionados: o Explorer chama o verbo uma vez por arquivo (um processo por arquivo); a instancia
; unica (mutex + pipe) encaminha cada um a janela ja aberta, que abre todos como abas. MultiSelectModel fica no
; padrao do Windows de proposito (o verbo some com mais de 15 itens selecionados): "Player" tiraria o limite e
; deixaria o Explorer lancar dezenas de processos de uma vez. uninsdeletekey SO na chave raiz de cada verbo.
; Menu NOVO do Windows 11 (MSIX sparse, tools/msix): continua so para .pdf; nestes tipos o verbo aparece em
; "Mostrar mais opcoes" (menu classico).
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.jpg\shell\mPDFConverter"; ValueType: string; ValueName: "MUIVerb"; ValueData: "Converter em PDF com mPDF"; Flags: uninsdeletekey; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.jpg\shell\mPDFConverter"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\{#MyAppExeName},0"; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.jpg\shell\mPDFConverter\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.jpeg\shell\mPDFConverter"; ValueType: string; ValueName: "MUIVerb"; ValueData: "Converter em PDF com mPDF"; Flags: uninsdeletekey; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.jpeg\shell\mPDFConverter"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\{#MyAppExeName},0"; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.jpeg\shell\mPDFConverter\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.png\shell\mPDFConverter"; ValueType: string; ValueName: "MUIVerb"; ValueData: "Converter em PDF com mPDF"; Flags: uninsdeletekey; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.png\shell\mPDFConverter"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\{#MyAppExeName},0"; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.png\shell\mPDFConverter\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.bmp\shell\mPDFConverter"; ValueType: string; ValueName: "MUIVerb"; ValueData: "Converter em PDF com mPDF"; Flags: uninsdeletekey; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.bmp\shell\mPDFConverter"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\{#MyAppExeName},0"; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.bmp\shell\mPDFConverter\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.gif\shell\mPDFConverter"; ValueType: string; ValueName: "MUIVerb"; ValueData: "Converter em PDF com mPDF"; Flags: uninsdeletekey; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.gif\shell\mPDFConverter"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\{#MyAppExeName},0"; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.gif\shell\mPDFConverter\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.tif\shell\mPDFConverter"; ValueType: string; ValueName: "MUIVerb"; ValueData: "Converter em PDF com mPDF"; Flags: uninsdeletekey; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.tif\shell\mPDFConverter"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\{#MyAppExeName},0"; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.tif\shell\mPDFConverter\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.tiff\shell\mPDFConverter"; ValueType: string; ValueName: "MUIVerb"; ValueData: "Converter em PDF com mPDF"; Flags: uninsdeletekey; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.tiff\shell\mPDFConverter"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\{#MyAppExeName},0"; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.tiff\shell\mPDFConverter\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.webp\shell\mPDFConverter"; ValueType: string; ValueName: "MUIVerb"; ValueData: "Converter em PDF com mPDF"; Flags: uninsdeletekey; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.webp\shell\mPDFConverter"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\{#MyAppExeName},0"; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.webp\shell\mPDFConverter\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.heic\shell\mPDFConverter"; ValueType: string; ValueName: "MUIVerb"; ValueData: "Converter em PDF com mPDF"; Flags: uninsdeletekey; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.heic\shell\mPDFConverter"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\{#MyAppExeName},0"; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.heic\shell\mPDFConverter\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.heif\shell\mPDFConverter"; ValueType: string; ValueName: "MUIVerb"; ValueData: "Converter em PDF com mPDF"; Flags: uninsdeletekey; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.heif\shell\mPDFConverter"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\{#MyAppExeName},0"; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.heif\shell\mPDFConverter\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.svg\shell\mPDFConverter"; ValueType: string; ValueName: "MUIVerb"; ValueData: "Converter em PDF com mPDF"; Flags: uninsdeletekey; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.svg\shell\mPDFConverter"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\{#MyAppExeName},0"; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.svg\shell\mPDFConverter\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.svgz\shell\mPDFConverter"; ValueType: string; ValueName: "MUIVerb"; ValueData: "Converter em PDF com mPDF"; Flags: uninsdeletekey; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.svgz\shell\mPDFConverter"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\{#MyAppExeName},0"; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.svgz\shell\mPDFConverter\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.txt\shell\mPDFConverter"; ValueType: string; ValueName: "MUIVerb"; ValueData: "Converter em PDF com mPDF"; Flags: uninsdeletekey; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.txt\shell\mPDFConverter"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\{#MyAppExeName},0"; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.txt\shell\mPDFConverter\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.csv\shell\mPDFConverter"; ValueType: string; ValueName: "MUIVerb"; ValueData: "Converter em PDF com mPDF"; Flags: uninsdeletekey; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.csv\shell\mPDFConverter"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\{#MyAppExeName},0"; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.csv\shell\mPDFConverter\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.rtf\shell\mPDFConverter"; ValueType: string; ValueName: "MUIVerb"; ValueData: "Converter em PDF com mPDF"; Flags: uninsdeletekey; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.rtf\shell\mPDFConverter"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\{#MyAppExeName},0"; Tasks: converterpdf
Root: HKLM; Subkey: "Software\Classes\SystemFileAssociations\.rtf\shell\mPDFConverter\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Tasks: converterpdf

; Digitalizar (Tarefa 6): "Iniciar com o Windows" grava o valor mPDF no Run do HKCU ("<exe>" --bandeja)
; pelo PROPRIO app, so quando o usuario liga a opcao. ValueType none + dontcreatekey: a instalacao nao cria
; nem grava nada; uninsdeletevalue: a desinstalacao apaga o valor. Limite: HKCU aqui e o do usuario que
; DESINSTALA (o desinstalador roda elevado, normalmente como o mesmo usuario); para outros usuarios o valor
; que sobrar aponta para um exe que nao existe mais e o Windows so o ignora.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "mPDF"; Flags: uninsdeletevalue dontcreatekey

; v2.22.0 (navegadores): a chave da POSSE das politicas (quais valores o mPDF criou + a marca DesligadoPeloUsuario) e
; gravada pelo app (`--navegadores=...`). dontcreatekey: a instalacao nao a cria; uninsdeletekey: a desinstalacao a apaga
; (o Inno registra a remocao mesmo com dontcreatekey), DEPOIS do [UninstallRun] que desliga as politicas. Sem Tasks: o
; app/RMM pode ter ligado depois de uma instalacao com a task desmarcada.
Root: HKLM; Subkey: "Software\mPDF\Navegadores"; ValueType: none; Flags: uninsdeletekey dontcreatekey

; A configuracao do usuario (%AppData%\mPDF) NAO e tocada pelo instalador nem pelo
; desinstalador - sobrevive a desinstalacoes/atualizacoes (ver docs/rollout.md).

[Run]
; Plano 18 (Task 2): reabre o mPDF ao FIM da instalacao. Funciona TAMBEM em modo silencioso porque NAO
; tem `skipifsilent` (com skipifsilent o relaunch seria pulado no /VERYSILENT, e o app nao voltaria
; sozinho apos a atualizacao silenciosa). `runasoriginaluser`: o app reaberto roda DES-ELEVADO, como o
; usuario, nao como admin (o instalador roda elevado - sem essa flag o app herdaria a elevacao).
; `nowait`: nao bloqueia o encerramento do instalador esperando o app; `postinstall`: passo pos-copia.
; `Check: DeveReabrir`: o update do RMM (`/update`) lanca o instalador com o parametro custom /NORELAUNCH
; (ver SilentUpdateInstaller.ParametroNaoReabrir) para NAO reabrir o app na estacao - a funcao [Code]
; abaixo devolve False quando /NORELAUNCH esta na linha de comando, pulando este relaunch. O botao
; "Atualizar" da UI NAO passa /NORELAUNCH, entao continua reabrindo (comportamento identico ao de hoje).
; v2.22.0 (navegadores): aplica as politicas dos navegadores pelo PROPRIO exe (unico lugar que grava; ver
; LinhaDeComandoNavegadores). `instalacao` = liga, A MENOS que alguem tenha desligado antes (chave das Configuracoes, RMM
; com --navegadores=desligar): a atualizacao silenciosa nao religa o que a pessoa desligou. Elevado como o instalador
; (sem runasoriginaluser: grava no HKLM) - no RMM isso e SYSTEM, e o modo de linha de comando sai antes de janela,
; instancia unica, bandeja e config do usuario. runhidden + waituntilterminated; sem postinstall/skipifsilent (vale no
; /VERYSILENT); ANTES do relaunch. Codigo de saida diferente de 0 nao aborta a instalacao (o Inno so registra no log).
; Revisao (I3): so com a task fileassoc - sem ela o mPDF nao esta em RegisteredApplications, nem aparece na tela do
; Windows para ser escolhido, e os navegadores passariam a baixar o PDF para o leitor ANTIGO (o exe tambem recusa,
; codigo 3).
Filename: "{app}\{#MyAppExeName}"; Parameters: "--navegadores=instalacao"; StatusMsg: "Configurando os navegadores..."; Flags: runhidden waituntilterminated; Tasks: navegadores and fileassoc
Filename: "{app}\{#MyAppExeName}"; Description: "Iniciar o mPDF"; Flags: nowait postinstall runasoriginaluser; Check: DeveReabrir

[UninstallRun]
; Digitalizar (Tarefa 6): antes de apagar os arquivos, o proprio mPDF remove o registro das notificacoes do
; Windows (ToastNotificationManagerCompat.Uninstall: AUMID e servidor COM do ativador no HKCU + icone em cache
; no LocalAppData) e o valor mPDF do Run do HKCU. runhidden: sem janela; o app sai sozinho em seguida.
; Revisao final (Minor 1) - perfil: o desinstalador roda elevado e [UninstallRun] nao aceita runasoriginaluser
; (so [Run]; ExecAsOriginalUser nao existe na desinstalacao). Pelo Painel/Configuracoes o elevado e o MESMO usuario
; (UAC de consentimento): o HKCU limpo e o certo. Pelo RMM (SYSTEM) ou por outro admin, o HKCU limpo e o dele; no
; perfil do usuario sobram o valor Run e o AUMID apontando para um exe que nao existe - o Windows ignora os dois.
; Decisao: manter aqui (cobre o caso comum) e documentar em docs/rollout.md; numa reinstalacao a copia instalada do
; app reescreve o Run na partida (InicializacaoComWindows.Sincronizar).
Filename: "{app}\{#MyAppExeName}"; Parameters: "--limpar-notificacoes"; Flags: runhidden waituntilterminated; RunOnceId: "mPDFLimparNotificacoes"
; v2.22.0 (navegadores): desliga as politicas dos navegadores - apaga SO os valores que o mPDF criou (a chave da posse
; diz quais; politica de outro administrador fica). Sem Tasks: pode ter sido ligado depois pelo app ou pelo RMM. Roda
; elevado (desinstalador), o que o HKLM exige.
Filename: "{app}\{#MyAppExeName}"; Parameters: "--navegadores=desligar"; Flags: runhidden waituntilterminated; RunOnceId: "mPDFDesligarNavegadores"

[Code]
// ---------------------------------------------------------------------------------------------------------------
// Revisao final C1 - "sair para atualizar". Antes de instalar/desinstalar: pede a TODA instancia do mPDF (qualquer
// sessao, inclusive a escondida no icone da bandeja) que saia, pelo evento global que o app escuta
// (SingleInstanceNames.EncerrarParaAtualizarEventName); espera o farol (SingleInstanceNames.UpdateAppMutexName)
// sumir por ate ESPERA_MS - o app salva um lote aberto (prazo de 10 s, ServicoDigitalizacaoRapida.
// PrazoParaSalvarAoSair) e solta camera/atalho/farol. Depois rearma o evento (ResetEvent: uma instancia aberta em
// seguida nao pode encontrar o evento ainda ligado). Uma instancia com documento nao salvo NAO sai: o instalador
// interativo pede para fechar (Repetir/Cancelar); o silencioso (/SUPPRESSMSGBOXES) responde Cancelar e sai com erro -
// o RMM tenta de novo. API do Windows direto do Pascal Script (OpenEventW/SetEvent/ResetEvent): nao depende do exe
// antigo (2.19 nem tem o evento: OpenEvent falha e so a espera do farol vale) nem roda nada do {app} como SYSTEM.
const
  MPDF_FAROL = 'Global\mPDF-Update-Mutex-C267C7BD';
  MPDF_EVENTO_ENCERRAR = 'Global\mPDF-Encerrar-Para-Atualizar-C267C7BD';
  EVENT_MODIFY_STATE = $0002;
  ESPERA_MS = 30000;
  PASSO_MS = 250;

function OpenEvent(dwDesiredAccess: DWORD; bInheritHandle: BOOL; lpName: String): THandle;
  external 'OpenEventW@kernel32.dll stdcall';
function SetEvent(hEvent: THandle): BOOL;
  external 'SetEvent@kernel32.dll stdcall';
function ResetEvent(hEvent: THandle): BOOL;
  external 'ResetEvent@kernel32.dll stdcall';
function CloseHandle(hObject: THandle): BOOL;
  external 'CloseHandle@kernel32.dll stdcall';

// True = farol livre (nenhum mPDF aberto, ou todos sairam a tempo).
function EncerrarInstanciasEEsperar(): Boolean;
var
  Evento: THandle;
  Esperado: Integer;
begin
  Result := not CheckForMutexes(MPDF_FAROL);
  if Result then
    Exit;
  Evento := OpenEvent(EVENT_MODIFY_STATE, False, MPDF_EVENTO_ENCERRAR);
  if Evento <> 0 then
    SetEvent(Evento);
  Esperado := 0;
  while CheckForMutexes(MPDF_FAROL) and (Esperado < ESPERA_MS) do
  begin
    Sleep(PASSO_MS);
    Esperado := Esperado + PASSO_MS;
  end;
  if Evento <> 0 then
  begin
    ResetEvent(Evento);
    CloseHandle(Evento);
  end;
  Result := not CheckForMutexes(MPDF_FAROL);
end;

// Mesma pergunta para instalar e desinstalar. Silencioso: SuppressibleMsgBox devolve o padrao (Cancelar).
function MpdfLiberado(): Boolean;
begin
  Result := EncerrarInstanciasEEsperar();
  while not Result do
  begin
    if SuppressibleMsgBox('O mPDF está aberto com documentos não salvos (ou em outra sessão do Windows).' + #13#10 + #13#10 +
      'Salve e feche o mPDF e clique em Repetir, ou em Cancelar para sair.',
      mbError, MB_RETRYCANCEL, IDCANCEL) <> IDRETRY then
      Exit;
    Result := EncerrarInstanciasEEsperar();
  end;
end;

function InitializeSetup(): Boolean;
begin
  Result := MpdfLiberado();
end;

function InitializeUninstall(): Boolean;
begin
  Result := MpdfLiberado();
end;

// Devolve False quando /NORELAUNCH esta na linha de comando (update silencioso do RMM: nao reabre o
// mPDF na estacao). Sem o parametro, devolve True e o relaunch da secao [Run] acontece como sempre.
function DeveReabrir(): Boolean;
var
  i: Integer;
begin
  Result := True;
  for i := 1 to ParamCount do
    if CompareText(ParamStr(i), '/NORELAUNCH') = 0 then
    begin
      Result := False;
      Exit;
    end;
end;
