using System.Runtime.InteropServices;

namespace mPdf.App.Services;

/// Abrir imagens (Task 1, revisão I2): o contêiner HEIF (WIC) existir NÃO basta — a foto HEIC é vídeo
/// HEVC por dentro, decodificado por um MFT do Media Foundation (as "Extensões de Vídeo HEVC" da Store, ou
/// um decodificador de hardware do driver). Sem ele o decodificador HEIF falha e o usuário veria
/// "arquivo corrompido". Pergunta ao próprio Media Foundation (`MFTEnumEx`, categoria de decodificador de
/// vídeo, entrada MFVideoFormat_HEVC, todos os tipos de MFT — inclusive os empacotados da Store).
internal static class MediaFoundationCodecs
{
    private static readonly Guid MftCategoryVideoDecoder = new("d6c02d4b-6833-45b4-971a-05a4b04bab91");
    private static readonly Guid MfMediaTypeVideo = new("73646976-0000-0010-8000-00aa00389b71");
    private static readonly Guid MfVideoFormatHevc = new("43564548-0000-0010-8000-00aa00389b71"); // FourCC 'HEVC'

    private const uint MftEnumFlagAll = 0x3F; // SYNCMFT|ASYNCMFT|HARDWARE|FIELDOFUSE|LOCALMFT|TRANSCODE_ONLY

    [StructLayout(LayoutKind.Sequential)]
    private struct MftRegisterTypeInfo
    {
        public Guid MajorType;
        public Guid SubType;
    }

    [DllImport("mfplat.dll")]
    private static extern int MFTEnumEx(Guid category, uint flags, in MftRegisterTypeInfo inputType, IntPtr outputType,
        out IntPtr activates, out uint count);

    /// `true` se há pelo menos 1 decodificador de vídeo HEVC registrado. Qualquer falha -> `false`.
    public static bool TemDecodificadorHevc()
    {
        try
        {
            var entrada = new MftRegisterTypeInfo { MajorType = MfMediaTypeVideo, SubType = MfVideoFormatHevc };
            int hr = MFTEnumEx(MftCategoryVideoDecoder, MftEnumFlagAll, entrada, IntPtr.Zero, out var lista, out uint n);
            if (lista != IntPtr.Zero)
            {
                for (int i = 0; i < n; i++)
                {
                    IntPtr activate = Marshal.ReadIntPtr(lista, i * IntPtr.Size);
                    if (activate != IntPtr.Zero) Marshal.Release(activate);
                }
                Marshal.FreeCoTaskMem(lista);
            }
            return hr >= 0 && n > 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or SEHException)
        {
            return false; // Windows sem Media Foundation (ex.: edição N sem o Media Feature Pack)
        }
    }
}
