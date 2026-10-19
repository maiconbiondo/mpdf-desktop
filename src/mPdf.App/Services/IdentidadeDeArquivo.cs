using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace mPdf.App.Services;

/// Revisão final M2 (plano 2026-10-17): dois caminhos são o MESMO arquivo? Compara a identidade do NTFS (número de
/// série do volume + índice do arquivo, `GetFileInformationByHandle`), não a grafia: pega link físico (`mklink /H`),
/// `\\localhost\C$\...` x `C:\...`, unidade mapeada x UNC, `subst`, junção/symlink de pasta. Usado pela guarda
/// "nunca gravar o PDF por cima do original" de uma aba convertida (`MainViewModel.RecusaSobrescreverOriginal`).
internal static class IdentidadeDeArquivo
{
    /// true só quando os DOIS existem e têm a mesma identidade. Inexistente, ilegível ou erro -> false (quem chama
    /// também compara os caminhos por texto).
    public static bool MesmoArquivo(string a, string b)
    {
        var ia = Identidade(a);
        if (ia is null) return false;
        var ib = Identidade(b);
        return ib is not null && ia.Value == ib.Value;
    }

    private static (uint Volume, uint Alto, uint Baixo)? Identidade(string caminho)
    {
        try
        {
            if (!File.Exists(caminho)) return null;
            // acesso 0 (só atributos) + compartilhamento total: funciona com o arquivo aberto/travado por outro programa
            using SafeFileHandle h = CreateFile(caminho, 0, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero,
                FileMode.Open, 0, IntPtr.Zero);
            if (h.IsInvalid) return null;
            if (!GetFileInformationByHandle(h, out var info)) return null;
            return (info.VolumeSerialNumber, info.FileIndexHigh, info.FileIndexLow);
        }
        catch (Exception) { return null; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, LastAccessTime, LastWriteTime;
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string lpFileName, uint dwDesiredAccess, FileShare dwShareMode,
        IntPtr lpSecurityAttributes, FileMode dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle hFile, out ByHandleFileInformation lpFileInformation);
}
