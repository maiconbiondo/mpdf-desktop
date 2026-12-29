using System.Security.Cryptography;
using System.Text;
using iText.Commons.Exceptions;
using iText.Kernel.Exceptions;
using iText.Kernel.Pdf;

namespace mPdf.Editing;

/// PDF com SENHA PARA ABRIR (v2.24). O PDFium (Docnet) e os ~40 pontos do app que leem o snapshot não recebem senha;
/// em vez de passá-la a todos, a abertura DESTRAVA o PDF em memória e o app inteiro trabalha sobre os bytes destravados.
/// A proteção original volta ao GRAVAR (`PdfDestravado.Proteger`): o arquivo em disco nunca perde a senha.
///
/// Só senha de ABERTURA passa por aqui. PDF só com restrições (senha de proprietário, abre sem pedir nada) segue como
/// sempre: o PDFium abre e o motor recusa editar (`PdfPasswordRequiredException`).
public static class SenhaDePdf
{
    /// true = o PDF só abre com senha. Nunca lança: PDF corrompido/cifrado por certificado -> false (quem chama mantém
    /// o erro original da abertura).
    public static bool ExigeSenha(byte[] pdf)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        try
        {
            using var doc = new PdfDocument(new PdfReader(new MemoryStream(pdf)));
            return false;
        }
        catch (BadPasswordException) { return true; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return false; }
    }

    /// Abre com `senha` (a de abertura ou a de permissões). `null` = senha errada. Outra falha: `PdfEditingException`.
    public static PdfDestravado? Destravar(byte[] pdf, string senha)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        ArgumentNullException.ThrowIfNull(senha);
        foreach (var bytes in Candidatas(senha))
            if (Destravar(pdf, bytes) is { } aberto) return aberto;
        return null;
    }

    /// Mesma coisa com a senha já codificada (`PdfDestravado.SenhaUsada` — reabrir um arquivo que o próprio app protegeu).
    public static PdfDestravado? Destravar(byte[] pdf, byte[] senha)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        ArgumentNullException.ThrowIfNull(senha);
        try { return DestravarCom(pdf, senha); }
        catch (BadPasswordException) { return null; }
        catch (ITextException ex) { throw new PdfEditingException("Não foi possível abrir o PDF protegido por senha.", ex); }
    }

    /// PDF até a revisão 4 usa Latin-1 (PDFDocEncoding); AES-256 usa UTF-8. Só difere em senha com acento.
    private static IEnumerable<byte[]> Candidatas(string senha)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(senha);
        yield return utf8;
        if (senha.Any(c => c > 0x7F) && senha.All(c => c <= 0xFF)) yield return Encoding.Latin1.GetBytes(senha);
        string normal = senha.Normalize(NormalizationForm.FormKC);
        if (normal != senha) yield return Encoding.UTF8.GetBytes(normal);
    }

    private static PdfDestravado DestravarCom(byte[] pdf, byte[] senha)
    {
        bool dono;
        int permissoes, modo;
        byte[]? senhaDeAbertura;
        // 1) Só leitura: que senha é esta e o que ela permite (o /Encrypt some do trailer quando o documento é reescrito).
        var leitor = new PdfReader(new MemoryStream(pdf), new ReaderProperties().SetPassword(senha));
        using (var doc = new PdfDocument(leitor))
        {
            dono = leitor.IsOpenedWithFullPermission();
            permissoes = leitor.GetPermissions();
            modo = leitor.GetCryptoMode() & 7; // sem os bits de "metadados/anexos"
            senhaDeAbertura = !dono ? senha
                : modo >= EncryptionConstants.ENCRYPTION_AES_256 // AES-256 e AES-GCM
                    ? (AbreComoUsuario(doc.GetTrailer().GetAsDictionary(PdfName.Encrypt), senha) ? senha : null)
                    : leitor.ComputeUserPassword();
        }

        // 2) Cópia destravada. Ler com a senha de ABERTURA é legítimo; o iText só não deixa REESCREVER sem a de
        // permissões, e a cópia em memória é uma reescrita. As restrições do autor não se perdem: ver `podeEditar`.
        var reader = new PdfReader(new MemoryStream(pdf), new ReaderProperties().SetPassword(senha));
        reader.SetUnethicalReading(true);
        using var saida = new MemoryStream();
        using (var doc = new PdfDocument(reader, new PdfWriter(saida))) { }

        const int editar = EncryptionConstants.ALLOW_MODIFY_CONTENTS | EncryptionConstants.ALLOW_MODIFY_ANNOTATIONS;
        bool podeEditar = dono || (permissoes & editar) == editar;
        return new PdfDestravado(pdf, saida.ToArray(), senha, dono ? senha : null, senhaDeAbertura, permissoes, modo, podeEditar);
    }

    /// AES-256 aberto com a senha de permissões: ela é TAMBÉM a de abertura? (O iText testa a de permissões primeiro e
    /// não diz.) Confere contra o /U: revisão 6 = algoritmo 2.B da ISO 32000-2; revisão 5 (Acrobat 9) = SHA-256 simples.
    private static bool AbreComoUsuario(PdfDictionary? cifra, byte[] senha)
    {
        byte[]? u = cifra?.GetAsString(PdfName.U)?.GetValueBytes();
        if (u is null || u.Length < 40) return false;
        if (senha.Length > 127) senha = senha[..127];
        byte[] sal = u[32..40];
        byte[] hash = cifra!.GetAsNumber(PdfName.R)?.IntValue() == 5
            ? SHA256.HashData([.. senha, .. sal])
            : Hash2B(senha, sal);
        return CryptographicOperations.FixedTimeEquals(hash, u.AsSpan(0, 32));
    }

    private static byte[] Hash2B(byte[] senha, byte[] sal)
    {
        byte[] k = SHA256.HashData([.. senha, .. sal]);
        using var aes = Aes.Create();
        for (int rodada = 0; ; rodada++)
        {
            byte[] bloco = [.. senha, .. k];
            var k1 = new byte[bloco.Length * 64];
            for (int i = 0; i < 64; i++) bloco.CopyTo(k1, i * bloco.Length);
            aes.Key = k[..16];
            byte[] e = aes.EncryptCbc(k1, k.AsSpan(16, 16), PaddingMode.None);
            int resto = 0;
            for (int i = 0; i < 16; i++) resto += e[i]; // 256 mod 3 == 1 -> a soma dos bytes tem o mesmo resto
            k = (resto % 3) switch { 0 => SHA256.HashData(e), 1 => SHA384.HashData(e), _ => SHA512.HashData(e) };
            if (rodada >= 63 && e[^1] <= rodada + 1 - 32) return k[..32];
        }
    }
}

/// Resultado de `SenhaDePdf.Destravar`. Guarda as senhas só em memória, pelo tempo da aba aberta.
public sealed class PdfDestravado
{
    private readonly byte[]? _senhaDePermissoes;
    private readonly byte[]? _senhaDeAbertura;
    private readonly int _permissoes;
    private readonly int _modo;
    // Senha de permissões do autor é desconhecida quando se abriu com a de abertura: o arquivo regravado leva uma
    // aleatória, para as restrições continuarem valendo (nunca a própria senha de abertura, que as derrubaria).
    private readonly byte[] _aleatoria = Encoding.ASCII.GetBytes(Convert.ToHexString(RandomNumberGenerator.GetBytes(24)));

    internal PdfDestravado(byte[] original, byte[] semSenha, byte[] senha, byte[]? senhaDePermissoes,
        byte[]? senhaDeAbertura, int permissoes, int modo, bool podeEditar)
    {
        Original = original;
        SenhaUsada = senha;
        _senhaDePermissoes = senhaDePermissoes;
        _senhaDeAbertura = senhaDeAbertura;
        _permissoes = permissoes;
        _modo = modo;
        PodeEditar = podeEditar;
        // Autor bloqueou a edição e a senha dada é só a de abertura: em memória vira um PDF "só com restrições" (abre
        // sem senha, mesmas permissões) — o app já o trata: lê, busca, imprime, e o motor recusa editar.
        Bytes = podeEditar ? semSenha : Cifrar(semSenha, null, _aleatoria);
    }

    /// O arquivo como estava no disco, com a senha.
    public byte[] Original { get; }
    /// O que o app usa: abre sem pedir senha.
    public byte[] Bytes { get; }
    /// A senha digitada, na codificação que funcionou.
    public byte[] SenhaUsada { get; }
    /// false = o autor bloqueou a edição e a senha dada não é a de permissões.
    public bool PodeEditar { get; }
    /// true = aberto com a senha de abertura: a de permissões do autor é desconhecida e não sobrevive a uma regravação.
    public bool SenhaDePermissoesDesconhecida => _senhaDePermissoes is null;
    /// true = AES-256 aberto com a senha de permissões, sem como saber a de abertura: ao regravar, a senha digitada passa
    /// a valer para abrir e a de abertura antiga deixa de funcionar no arquivo novo.
    public bool SenhaDeAberturaDesconhecida => _senhaDeAbertura is null;

    /// Repõe a proteção em `pdf` (uma versão editada de `Bytes`, ou um pedaço dela): mesma senha de abertura, mesmas
    /// permissões. RC4 vira AES-128; AES-256 continua AES-256 (em PDF 1.x o iText grava a revisão 5, a do Acrobat 9).
    /// O resultado é reaberto com a senha antes de ser devolvido: nunca se grava por cima do original um arquivo que o
    /// próprio app não consegue abrir.
    public byte[] Proteger(byte[] pdf)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        try
        {
            byte[] protegido = Cifrar(pdf, _senhaDeAbertura ?? SenhaUsada, _senhaDePermissoes ?? _aleatoria);
            using var confere = new PdfDocument(new PdfReader(new MemoryStream(protegido), new ReaderProperties().SetPassword(SenhaUsada)));
            if (confere.GetNumberOfPages() == 0) throw new PdfEditingException("Não foi possível repor a senha do PDF.");
            return protegido;
        }
        catch (BadPasswordException ex) { throw PdfEditor.WrapPassword(ex); }
        catch (ITextException ex) { throw new PdfEditingException("Não foi possível repor a senha do PDF.", ex); }
    }

    private byte[] Cifrar(byte[] pdf, byte[]? abertura, byte[] permissoesSenha)
    {
        int modo = _modo >= EncryptionConstants.ENCRYPTION_AES_256
            ? EncryptionConstants.ENCRYPTION_AES_256 : EncryptionConstants.ENCRYPTION_AES_128;
        using var saida = new MemoryStream();
        var props = new WriterProperties().SetStandardEncryption(abertura, permissoesSenha, _permissoes, modo,
            macProperties: null); // em PDF 2.0 o iText acrescenta um MAC que ele mesmo não consegue reler depois
        using (var doc = new PdfDocument(new PdfReader(new MemoryStream(pdf)), new PdfWriter(saida, props))) { }
        return saida.ToArray();
    }
}
